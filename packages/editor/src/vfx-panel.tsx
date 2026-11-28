import type { Nullable, Optional } from "@icicle-engine/core/protocol-client";
import type { JSX } from "@solidjs/web";
import { createEffect, createMemo, createSignal, For, onCleanup, onSettled, Show } from "solid-js";
import type { Session } from "./app-sessions.ts";
import { type ColorStorage, formatHex, shownColor } from "./color.ts";
import { m } from "./i18n/i18n.ts";
import type { CommandUi } from "./menu.tsx";
import {
  Copy,
  Maximize,
  Pause,
  Play,
  Plus,
  RotateCcw,
  Save,
  Sparkles,
  Trash2,
  Unlink,
  Zap,
  ZoomIn,
  ZoomOut,
} from "./theme/icons.ts";
import { Banner } from "./ui/banner.tsx";
import { Button, IconButton } from "./ui/button.tsx";
import { Checkbox } from "./ui/checkbox.tsx";
import { ColorField } from "./ui/color-field.tsx";
import { EmptyState } from "./ui/empty-state.tsx";
import { NumberField } from "./ui/number-field.tsx";
import { PropertyRow } from "./ui/property-row.tsx";
import { Select } from "./ui/select.tsx";
import { SliderField } from "./ui/slider-field.tsx";
import { VectorField } from "./ui/vector-field.tsx";
import { type VfxEditor, vfxEditor, vfxPreview, vfxWorkspaceOf } from "./vfx-editor.ts";
import {
  addColorStop,
  addEmitter,
  addSizeStop,
  canConnectSubEmitter,
  computeDefaultGraphLayout,
  connectSubEmitter,
  defaultRibbonDoc,
  disconnectSubEmitter,
  duplicateEmitter,
  edgeBezierPath,
  fitViewTransform,
  graphBounds,
  MAX_VFX_CAPACITY,
  MAX_VFX_CURVE_STOPS,
  MAX_VFX_EMITTERS,
  moveNode,
  NODE_HEIGHT,
  NODE_WIDTH,
  nodeIdOf,
  removeColorStop,
  removeEmitter,
  removeSizeStop,
  updateColorStop,
  updateEmitter,
  updateSizeStop,
  type Vec2,
  type Vec3,
  type Vec4,
  VFX_BLEND_MODES,
  VFX_COLLISION_MODES,
  VFX_LOCAL_FORCE_KINDS,
  VFX_RENDER_MODES,
  VFX_RIBBON_UV_MODES,
  VFX_SHAPE_KINDS,
  VFX_SIMULATION_SPACES,
  VFX_SORT_MODES,
  VFX_SUB_TRIGGERS,
  type VfxBlendMode,
  type VfxCollisionMode,
  type VfxColorKey,
  type VfxDoc,
  type VfxEmitterDoc,
  type VfxLocalForceKind,
  type VfxNode,
  type VfxPoint,
  type VfxRenderMode,
  type VfxRibbonUvMode,
  type VfxShapeKind,
  type VfxSimulationSpace,
  type VfxSizeKey,
  type VfxSortMode,
  type VfxStageKind,
  type VfxSubEmitterTrigger,
} from "./vfx-graph.ts";
import "./vfx-panel.css";

const LINEAR_RGBA: ColorStorage = { space: "linear", alpha: true, premultiplied: false };

const editors = new WeakMap<Element, VfxEditor>();

/** The VFX editor holding focus, if focus is inside one: Undo and Redo act on its file history. */
export const focusedVfxEditor = (doc: Document): Optional<VfxEditor> => {
  const holder = doc.activeElement?.closest("[data-vfx-editor]");
  return holder ? editors.get(holder) : undefined;
};

const stageTitle = (stage: VfxStageKind): string => {
  switch (stage) {
    case "spawn":
      return m().vfx.stageSpawn;
    case "shape":
      return m().vfx.stageShape;
    case "init":
      return m().vfx.stageInit;
    case "update":
      return m().vfx.stageUpdate;
    case "collision":
      return m().vfx.stageCollision;
    case "render":
      return m().vfx.stageRender;
  }
};

const stageSummary = (em: VfxEmitterDoc, stage: VfxStageKind): { text: string; data: boolean } => {
  switch (stage) {
    case "spawn":
      return {
        text:
          em.spawn.bursts.length > 0
            ? m().vfx.summaryBursts({ count: em.spawn.bursts.length })
            : m().vfx.summaryRate({ rate: em.spawn.rate }),
        data: false,
      };
    case "shape":
      return { text: em.shape.kind, data: true };
    case "init":
      return { text: `${em.init.lifetime[0]}..${em.init.lifetime[1]}s`, data: true };
    case "update":
      return {
        text: m().vfx.summaryStops({
          count: em.update.sizeOverLife.length + em.update.colorOverLife.length,
        }),
        data: false,
      };
    case "collision":
      return { text: em.update.collision.mode, data: true };
    case "render":
      return { text: `${em.render.mode} · ${em.render.blend}`, data: true };
  }
};

const stopColorCss = (rgba: readonly [number, number, number, number]): string =>
  formatHex(shownColor(rgba, LINEAR_RGBA), true);

function gradientCss(stops: readonly VfxColorKey[]): string {
  const first = stops[0];
  if (!first) return "var(--text-primary)";
  if (stops.length === 1) {
    const c = stopColorCss([first[1], first[2], first[3], first[4]]);
    return `linear-gradient(90deg, ${c}, ${c})`;
  }
  const parts = stops.map(
    ([t, r, g, b, a]) => `${stopColorCss([r, g, b, a])} ${Math.round(t * 100)}%`,
  );
  return `linear-gradient(90deg, ${parts.join(", ")})`;
}

function sizePolylinePoints(stops: readonly VfxSizeKey[]): string {
  const list: readonly VfxSizeKey[] =
    stops.length > 0
      ? stops
      : [
          [0, 1],
          [1, 1],
        ];
  const maxVal = Math.max(1, ...list.map(([, v]) => v));
  return list
    .map(([t, v]) => {
      const x = (t * 100).toFixed(1);
      const y = (58 - (v / maxVal) * 52).toFixed(1);
      return `${x},${y}`;
    })
    .join(" ");
}

/**
 * Interactive `.ivfx` Visual Node Graph Dock panel: pans, zooms, drags stage nodes, wires
 * acyclic sub-emitter edges, edits all 6 pipeline stages with live `asset.preview`, and drives
 * `particles.preview`, `particles.burst`, and `particles.stats`.
 */
export function VfxPanel(props: {
  sessions: { readonly edit: Session; readonly others: () => readonly Session[] };
  ui: CommandUi;
}): JSX.Element {
  const workspace = vfxWorkspaceOf(props.sessions.edit);
  const vfxPaths = createMemo(() =>
    props.sessions.edit.assets.paths().filter((p) => p.endsWith(".ivfx")),
  );

  return (
    <div class="icicle-vfx">
      <Show
        when={workspace.openPath()}
        keyed
        fallback={
          <EmptyState icon={<Sparkles />} title={m().vfx.empty}>
            <Button variant="primary" onClick={() => props.ui.commands.execute("assets.newVfx")}>
              <Plus />
              {m().vfx.createNew}
            </Button>
            <div class="icicle-vfx-empty-list">
              <Show
                when={vfxPaths().length > 0}
                fallback={<p class="icicle-vfx-muted">{m().vfx.noAssets}</p>}
              >
                <ul>
                  <For each={vfxPaths()}>
                    {(path) => (
                      <li>
                        <Button onClick={() => workspace.open(path)}>
                          <span translate="no">{path}</span>
                        </Button>
                      </li>
                    )}
                  </For>
                </ul>
              </Show>
            </div>
          </EmptyState>
        }
      >
        {(path) => (
          <VfxGraphView
            path={path}
            sessions={props.sessions}
            vfxPaths={vfxPaths}
            onOpenPath={(next) => workspace.open(next)}
          />
        )}
      </Show>
    </div>
  );
}

interface WireDraft {
  readonly fromEmitter: number;
  readonly trigger: VfxSubEmitterTrigger;
  readonly x1: number;
  readonly y1: number;
  readonly x2: number;
  readonly y2: number;
}

function VfxGraphView(props: {
  path: string;
  sessions: { readonly edit: Session; readonly others: () => readonly Session[] };
  vfxPaths: () => readonly string[];
  onOpenPath: (path: string) => void;
}): JSX.Element {
  const { edit } = props.sessions;
  const workspace = vfxWorkspaceOf(edit);
  const editor = vfxEditor(props.path, props.sessions);
  const preview = vfxPreview(
    edit,
    () => props.path,
    () => workspace.boundEntity(),
  );
  onCleanup(() => {
    preview.dispose();
    void editor.close().catch(edit.report);
  });

  let rootEl!: HTMLDivElement;
  let canvasEl!: HTMLElement;
  onSettled(() => {
    editors.set(rootEl, editor);
    void preview.refreshStats();
  });

  const [selectedEmitter, setSelectedEmitter] = createSignal(0);
  const [selectedStage, setSelectedStage] = createSignal<VfxStageKind>("spawn");
  const [pan, setPan] = createSignal<VfxPoint>({ x: 0, y: 0 });
  const [zoom, setZoom] = createSignal(1);
  const [panning, setPanning] = createSignal(false);
  const [cycleError, setCycleError] = createSignal(false);
  const [wireDraft, setWireDraft] = createSignal<Optional<WireDraft>>(undefined);

  const layout = createMemo(() => {
    const d = editor.doc();
    if (!d) return undefined;
    return computeDefaultGraphLayout(d, workspace.positionsOf(props.path));
  });

  // Keep selected emitter index within bounds when emitters are deleted or external edits reload.
  createEffect(
    () => editor.doc()?.emitters.length ?? 0,
    (count) => {
      if (count > 0 && selectedEmitter() >= count) setSelectedEmitter(count - 1);
    },
  );

  const applyEdit = (next: VfxDoc) => {
    setCycleError(false);
    editor.edit(next);
  };

  const patchEmitter = (index: number, fn: (em: VfxEmitterDoc) => VfxEmitterDoc) => {
    const d = editor.doc();
    if (!d) return;
    applyEdit(updateEmitter(d, index, fn));
  };

  const handleLink = (fromEmitter: number, toEmitter: number, trigger: VfxSubEmitterTrigger) => {
    const d = editor.doc();
    if (!d) return;
    const res = connectSubEmitter(d, fromEmitter, toEmitter, trigger);
    if (!res) {
      setCycleError(true);
      return;
    }
    setCycleError(false);
    editor.edit(res.doc);
    setSelectedEmitter(res.toIndex);
  };

  const handleFitView = () => {
    const lay = layout();
    if (!lay || !canvasEl) return;
    const rect = canvasEl.getBoundingClientRect();
    const fit = fitViewTransform(graphBounds(lay.nodes), rect.width || 800, rect.height || 420);
    setPan({ x: fit.x, y: fit.y });
    setZoom(fit.scale);
  };

  const screenToGraph = (clientX: number, clientY: number): VfxPoint => {
    const rect = canvasEl.getBoundingClientRect();
    const s = zoom();
    const p = pan();
    return {
      x: (clientX - rect.left - p.x) / s,
      y: (clientY - rect.top - p.y) / s,
    };
  };

  const handleWheel = (event: WheelEvent) => {
    event.preventDefault();
    const rect = canvasEl.getBoundingClientRect();
    const mx = event.clientX - rect.left;
    const my = event.clientY - rect.top;
    const oldScale = zoom();
    const factor = event.deltaY < 0 ? 1.12 : 1 / 1.12;
    const nextScale = Math.min(2, Math.max(0.25, oldScale * factor));
    const p = pan();
    const ratio = nextScale / oldScale;
    setPan({ x: mx - (mx - p.x) * ratio, y: my - (my - p.y) * ratio });
    setZoom(nextScale);
  };

  const startPan = (event: PointerEvent) => {
    const target = event.target as Nullable<HTMLElement>;
    const isBg = target === canvasEl || target?.hasAttribute("data-canvas-bg");
    if (event.button !== 1 && !isBg) return;
    event.preventDefault();
    setPanning(true);
    const startX = event.clientX;
    const startY = event.clientY;
    const origin = pan();
    const win = canvasEl.ownerDocument.defaultView;
    const move = (e: PointerEvent) => {
      setPan({ x: origin.x + (e.clientX - startX), y: origin.y + (e.clientY - startY) });
    };
    const up = () => {
      setPanning(false);
      win?.removeEventListener("pointermove", move);
      win?.removeEventListener("pointerup", up);
    };
    win?.addEventListener("pointermove", move);
    win?.addEventListener("pointerup", up);
  };

  const startNodeDrag = (node: VfxNode, event: PointerEvent) => {
    if (event.button !== 0) return;
    const target = event.target as Nullable<HTMLElement>;
    if (target?.closest("[data-port-out], [data-port-in]")) return;
    event.stopPropagation();
    setSelectedEmitter(node.emitterIndex);
    setSelectedStage(node.stage);
    const startX = event.clientX;
    const startY = event.clientY;
    const basePos = { x: node.x, y: node.y };
    let moved = false;
    const win = canvasEl.ownerDocument.defaultView;
    const move = (e: PointerEvent) => {
      const dx = e.clientX - startX;
      const dy = e.clientY - startY;
      if (!moved && Math.hypot(dx, dy) < 3) return;
      moved = true;
      const s = zoom();
      const nextPos = { x: Math.round(basePos.x + dx / s), y: Math.round(basePos.y + dy / s) };
      workspace.setPositions(
        props.path,
        moveNode(workspace.positionsOf(props.path), node.id, nextPos),
      );
    };
    const up = () => {
      win?.removeEventListener("pointermove", move);
      win?.removeEventListener("pointerup", up);
    };
    win?.addEventListener("pointermove", move);
    win?.addEventListener("pointerup", up);
  };

  const startWireDrag = (node: VfxNode, trigger: VfxSubEmitterTrigger, event: PointerEvent) => {
    if (event.button !== 0) return;
    event.preventDefault();
    event.stopPropagation();
    const x1 = node.x + node.width / 2;
    const y1 = node.y + node.height;
    setWireDraft({ fromEmitter: node.emitterIndex, trigger, x1, y1, x2: x1, y2: y1 });
    const win = canvasEl.ownerDocument.defaultView;
    const move = (e: PointerEvent) => {
      const pt = screenToGraph(e.clientX, e.clientY);
      setWireDraft({ fromEmitter: node.emitterIndex, trigger, x1, y1, x2: pt.x, y2: pt.y });
    };
    const up = (e: PointerEvent) => {
      win?.removeEventListener("pointermove", move);
      win?.removeEventListener("pointerup", up);
      const draft = wireDraft();
      setWireDraft(undefined);
      if (!draft) return;
      const el = canvasEl.ownerDocument.elementFromPoint(e.clientX, e.clientY);
      const spawnNode = el?.closest<HTMLElement>('[data-stage="spawn"][data-emitter-index]');
      if (!spawnNode) return;
      const toEmitter = Number(spawnNode.dataset.emitterIndex);
      if (Number.isInteger(toEmitter)) {
        handleLink(draft.fromEmitter, toEmitter, draft.trigger);
      }
    };
    win?.addEventListener("pointermove", move);
    win?.addEventListener("pointerup", up);
  };

  const statsSummaryText = createMemo(() => {
    const s = preview.stats();
    if (!s) return undefined;
    const entity = preview.targetEntity();
    const detail = entity !== undefined ? s.details.find((d) => d.entity === entity) : s.details[0];
    const alive = detail
      ? detail.emitters.reduce((sum, em) => sum + (em.alive ?? em.spawnedLastStep), 0)
      : s.spawnedLastStep;
    const emitters = detail ? detail.emitters.length : s.emitters;
    const capacity = detail
      ? detail.emitters.reduce((sum, em) => sum + em.capacity, 0)
      : s.totalCapacity;
    return m().vfx.statsSummary({
      emitters,
      alive,
      capacity,
      kb: s.gpuBytes / 1024,
    });
  });

  const activeEmitter = (): Optional<VfxEmitterDoc> => editor.doc()?.emitters[selectedEmitter()];

  return (
    <div class="icicle-vfx" data-vfx-editor ref={rootEl} tabindex="-1">
      <div class="icicle-vfx-toolbar">
        <div class="icicle-vfx-toolbar-group">
          <span class="icicle-vfx-path" translate="no" title={props.path}>
            {props.path}
          </span>
          <Show when={props.vfxPaths().length > 1}>
            <Select
              label={m().vfx.openAssetLabel}
              translate="no"
              value={props.path}
              onChange={(next) => props.onOpenPath(next)}
            >
              <For each={props.vfxPaths()}>{(p) => <option value={p}>{p}</option>}</For>
            </Select>
          </Show>
          <Show when={editor.dirty()}>
            <span class="icicle-vfx-badge" data-dirty>
              {m().vfx.dirtyBadge}
            </span>
          </Show>
          <Button
            variant="primary"
            disabled={!editor.dirty()}
            onClick={() => void editor.commit().catch(edit.report)}
          >
            <Save />
            {m().vfx.save}
          </Button>
        </div>

        <span class="icicle-vfx-sep" />

        <div class="icicle-vfx-toolbar-group">
          <Button
            disabled={(editor.doc()?.emitters.length ?? 0) >= MAX_VFX_EMITTERS}
            onClick={() => {
              const d = editor.doc();
              if (!d) return;
              const next = addEmitter(d);
              if (next) {
                applyEdit(next);
                setSelectedEmitter(next.emitters.length - 1);
              }
            }}
          >
            <Plus />
            {m().vfx.addEmitter}
          </Button>
          <IconButton label={m().vfx.zoomOut} onClick={() => setZoom(Math.max(0.25, zoom() / 1.2))}>
            <ZoomOut />
          </IconButton>
          <span class="icicle-vfx-zoom">{m().vfx.zoomPercent({ scale: zoom() })}</span>
          <IconButton label={m().vfx.zoomIn} onClick={() => setZoom(Math.min(2, zoom() * 1.2))}>
            <ZoomIn />
          </IconButton>
          <IconButton label={m().vfx.fitView} onClick={handleFitView}>
            <Maximize />
          </IconButton>
        </div>

        <span class="icicle-vfx-sep" />

        <div class="icicle-vfx-toolbar-group">
          <IconButton
            label={preview.playing() ? m().vfx.pause : m().vfx.play}
            disabled={preview.targetEntity() === undefined}
            pressed={preview.playing()}
            onClick={() => void preview.togglePlay()}
          >
            {preview.playing() ? <Pause /> : <Play />}
          </IconButton>
          <IconButton
            label={m().vfx.reset}
            disabled={preview.targetEntity() === undefined}
            onClick={() => void preview.reset()}
          >
            <RotateCcw />
          </IconButton>
          <Button
            disabled={preview.targetEntity() === undefined}
            onClick={() => void preview.burst(selectedEmitter(), 16)}
          >
            <Zap />
            {m().vfx.burst}
          </Button>
          <span class="icicle-vfx-time">
            <NumberField
              label={m().vfx.previewTime}
              value={preview.time()}
              min={0}
              step={0.05}
              disabled={preview.targetEntity() === undefined}
              commit={(t) => void preview.scrub(t)}
            />
          </span>
        </div>

        <Show
          when={statsSummaryText()}
          fallback={
            <Show when={preview.targetEntity() === undefined}>
              <span class="icicle-vfx-stats">{m().vfx.noPreviewEntity}</span>
            </Show>
          }
        >
          {(text) => (
            <span class="icicle-vfx-stats" data-vfx-stats>
              {text()}
            </span>
          )}
        </Show>
      </div>

      <div class="icicle-vfx-banners">
        <Show when={editor.error()}>
          {(err) => (
            <Banner tone="error">
              <span translate="no">{err()}</span>
            </Banner>
          )}
        </Show>
        <Show when={editor.issues().length > 0}>
          <Banner tone="warning">
            <span translate="no">
              {editor
                .issues()
                .map((i) => (i.path ? `${i.path}: ${i.message}` : i.message))
                .join(" · ")}
            </span>
          </Banner>
        </Show>
        <Show when={cycleError()}>
          <Banner tone="warning">{m().vfx.cycleError}</Banner>
        </Show>
      </div>

      <div class="icicle-vfx-body">
        <section
          ref={canvasEl}
          class="icicle-vfx-canvas"
          aria-label={m().vfx.canvasLabel}
          data-canvas-bg
          data-panning={panning() ? "" : undefined}
          onWheel={handleWheel}
          onPointerDown={startPan}
        >
          <Show when={layout()}>
            {(lay) => (
              <div
                class="icicle-vfx-world"
                style={{
                  transform: `translate(${pan().x}px, ${pan().y}px) scale(${zoom()})`,
                }}
              >
                <svg class="icicle-vfx-edges" aria-hidden="true">
                  <For each={lay().edges}>
                    {(edge) => (
                      <path
                        class="icicle-vfx-edge"
                        data-edge-id={edge.id}
                        data-kind={edge.kind}
                        d={edgeBezierPath(edge.x1, edge.y1, edge.x2, edge.y2)}
                      />
                    )}
                  </For>
                  <Show when={wireDraft()}>
                    {(draft) => (
                      <path
                        class="icicle-vfx-edge-draft"
                        d={edgeBezierPath(draft().x1, draft().y1, draft().x2, draft().y2)}
                      />
                    )}
                  </Show>
                </svg>

                <For each={editor.doc()?.emitters ?? []}>
                  {(emitter, ei) => {
                    const spawnPos = () =>
                      lay().positions[nodeIdOf(ei(), "spawn")] ?? { x: 36, y: 56 };
                    return (
                      <div
                        class="icicle-vfx-emitter-header"
                        data-emitter-header={ei()}
                        style={{
                          left: `${spawnPos().x}px`,
                          top: `${spawnPos().y - 34}px`,
                        }}
                      >
                        <span class="icicle-vfx-emitter-index" translate="no">
                          {`#${ei()}`}
                        </span>
                        <span translate="no">{emitter.name}</span>
                        <IconButton
                          label={m().vfx.duplicateEmitter}
                          disabled={(editor.doc()?.emitters.length ?? 0) >= MAX_VFX_EMITTERS}
                          onClick={() => {
                            const d = editor.doc();
                            if (!d) return;
                            const next = duplicateEmitter(d, ei());
                            if (next) {
                              applyEdit(next);
                              setSelectedEmitter(next.emitters.length - 1);
                            }
                          }}
                        >
                          <Copy />
                        </IconButton>
                        <IconButton
                          label={m().vfx.deleteEmitter}
                          disabled={(editor.doc()?.emitters.length ?? 0) <= 1}
                          onClick={() => {
                            const d = editor.doc();
                            if (!d) return;
                            const next = removeEmitter(d, ei());
                            if (next) applyEdit(next);
                          }}
                        >
                          <Trash2 />
                        </IconButton>
                      </div>
                    );
                  }}
                </For>

                <For each={lay().nodes}>
                  {(node) => {
                    const emitter = () => editor.doc()?.emitters[node.emitterIndex];
                    const selected = () =>
                      selectedEmitter() === node.emitterIndex && selectedStage() === node.stage;
                    const summary = () => {
                      const em = emitter();
                      return em ? stageSummary(em, node.stage) : { text: "", data: true };
                    };
                    return (
                      // biome-ignore lint/a11y/useSemanticElements: node card contains interactive port buttons
                      // biome-ignore lint/a11y/useFocusableInteractive: Solid spells tabIndex as tabindex
                      <div
                        class="icicle-vfx-node"
                        role="button"
                        tabindex="0"
                        data-node-id={node.id}
                        data-emitter-index={node.emitterIndex}
                        data-stage={node.stage}
                        data-selected={selected() ? "" : undefined}
                        style={{
                          left: `${node.x}px`,
                          top: `${node.y}px`,
                          width: `${NODE_WIDTH}px`,
                          height: `${NODE_HEIGHT}px`,
                        }}
                        onPointerDown={(e) => startNodeDrag(node, e)}
                        onClick={() => {
                          setSelectedEmitter(node.emitterIndex);
                          setSelectedStage(node.stage);
                        }}
                        onKeyDown={(e) => {
                          if (e.key === "Enter" || e.key === " ") {
                            e.preventDefault();
                            setSelectedEmitter(node.emitterIndex);
                            setSelectedStage(node.stage);
                          }
                        }}
                      >
                        <span class="icicle-vfx-node-title">{stageTitle(node.stage)}</span>
                        <span
                          class="icicle-vfx-node-summary"
                          translate={summary().data ? "no" : undefined}
                        >
                          {summary().text}
                        </span>
                        <Show when={node.stage === "spawn"}>
                          <button
                            type="button"
                            class="icicle-vfx-port"
                            data-port-in
                            aria-label={m().vfx.subEmitterIn}
                            title={m().vfx.subEmitterIn}
                          />
                        </Show>
                        <Show when={node.stage === "update"}>
                          <button
                            type="button"
                            class="icicle-vfx-port"
                            data-port-out="onDeath"
                            aria-label={m().vfx.subEmitterOnDeath}
                            title={m().vfx.subEmitterOnDeath}
                            onPointerDown={(e) => startWireDrag(node, "onDeath", e)}
                          />
                        </Show>
                        <Show when={node.stage === "collision"}>
                          <button
                            type="button"
                            class="icicle-vfx-port"
                            data-port-out="onCollision"
                            aria-label={m().vfx.subEmitterOnCollision}
                            title={m().vfx.subEmitterOnCollision}
                            onPointerDown={(e) => startWireDrag(node, "onCollision", e)}
                          />
                        </Show>
                      </div>
                    );
                  }}
                </For>
              </div>
            )}
          </Show>
        </section>

        <aside class="icicle-vfx-inspector" aria-label={m().vfx.inspectorLabel}>
          <Show when={editor.doc()}>
            {(doc) => (
              <Show when={activeEmitter()}>
                {(em) => {
                  const ei = () => selectedEmitter();
                  const stage = () => selectedStage();
                  const update = (fn: (e: VfxEmitterDoc) => VfxEmitterDoc) =>
                    patchEmitter(ei(), fn);

                  return (
                    <>
                      <section class="icicle-vfx-section">
                        <div class="icicle-vfx-section-header">
                          <span>{m().vfx.emitterGeneral}</span>
                          <span translate="no">{em().name}</span>
                        </div>
                        <PropertyRow label={m().vfx.emitterName}>
                          <input
                            class="icicle-input"
                            type="text"
                            translate="no"
                            aria-label={m().vfx.emitterName}
                            value={em().name}
                            onChange={(e) => {
                              const name = e.currentTarget.value.trim();
                              if (name.length > 0) update((cur) => ({ ...cur, name }));
                            }}
                          />
                        </PropertyRow>
                        <PropertyRow label={m().vfx.capacity}>
                          <NumberField
                            label={m().vfx.capacity}
                            integer
                            min={1}
                            max={MAX_VFX_CAPACITY}
                            value={em().capacity}
                            commit={(capacity) => update((cur) => ({ ...cur, capacity }))}
                          />
                        </PropertyRow>
                        <PropertyRow label={m().vfx.duration}>
                          <NumberField
                            label={m().vfx.duration}
                            min={0.01}
                            value={em().duration}
                            commit={(duration) => update((cur) => ({ ...cur, duration }))}
                          />
                        </PropertyRow>
                        <PropertyRow label={m().vfx.looping}>
                          <Checkbox
                            label={m().vfx.looping}
                            checked={em().looping}
                            onChange={(looping) => update((cur) => ({ ...cur, looping }))}
                          />
                        </PropertyRow>
                        <PropertyRow label={m().vfx.startDelay}>
                          <NumberField
                            label={m().vfx.startDelay}
                            min={0}
                            value={em().startDelay}
                            commit={(startDelay) => update((cur) => ({ ...cur, startDelay }))}
                          />
                        </PropertyRow>
                        <PropertyRow label={m().vfx.prewarm}>
                          <Checkbox
                            label={m().vfx.prewarm}
                            checked={em().prewarm}
                            onChange={(prewarm) => update((cur) => ({ ...cur, prewarm }))}
                          />
                        </PropertyRow>
                        <PropertyRow label={m().vfx.simulationSpace}>
                          <Select
                            label={m().vfx.simulationSpace}
                            translate="no"
                            value={em().simulationSpace}
                            onChange={(v) =>
                              update((cur) => ({
                                ...cur,
                                simulationSpace: v as VfxSimulationSpace,
                              }))
                            }
                          >
                            <For each={VFX_SIMULATION_SPACES}>
                              {(space) => <option value={space}>{space}</option>}
                            </For>
                          </Select>
                        </PropertyRow>
                        <PropertyRow label={m().vfx.effectBounds}>
                          <VectorField
                            label={m().vfx.effectBounds}
                            value={doc().boundsHalfExtent}
                            min={0}
                            commit={(i, v) => {
                              const next = [...doc().boundsHalfExtent] as [number, number, number];
                              next[i] = v;
                              applyEdit({ ...doc(), boundsHalfExtent: next });
                            }}
                          />
                        </PropertyRow>
                      </section>

                      <section class="icicle-vfx-section" data-inspector-stage={stage()}>
                        <div class="icicle-vfx-section-header">
                          <span>{stageTitle(stage())}</span>
                        </div>

                        <Show when={stage() === "spawn"}>
                          <SpawnStageInspector
                            doc={doc()}
                            emitterIndex={ei()}
                            emitter={em()}
                            onUpdate={update}
                            onDisconnect={() => applyEdit(disconnectSubEmitter(doc(), ei()))}
                          />
                        </Show>

                        <Show when={stage() === "shape"}>
                          <ShapeStageInspector emitter={em()} onUpdate={update} />
                        </Show>

                        <Show when={stage() === "init"}>
                          <InitStageInspector emitter={em()} onUpdate={update} />
                        </Show>

                        <Show when={stage() === "update"}>
                          <UpdateStageInspector
                            doc={doc()}
                            emitterIndex={ei()}
                            emitter={em()}
                            onUpdate={update}
                            onLink={(to) => handleLink(ei(), to, "onDeath")}
                            onDisconnect={(childIdx) =>
                              applyEdit(disconnectSubEmitter(doc(), childIdx))
                            }
                          />
                        </Show>

                        <Show when={stage() === "collision"}>
                          <CollisionStageInspector
                            doc={doc()}
                            emitterIndex={ei()}
                            emitter={em()}
                            onUpdate={update}
                            onLink={(to) => handleLink(ei(), to, "onCollision")}
                            onDisconnect={(childIdx) =>
                              applyEdit(disconnectSubEmitter(doc(), childIdx))
                            }
                          />
                        </Show>

                        <Show when={stage() === "render"}>
                          <RenderStageInspector emitter={em()} onUpdate={update} />
                        </Show>
                      </section>
                    </>
                  );
                }}
              </Show>
            )}
          </Show>
        </aside>
      </div>
    </div>
  );
}

function RangePair(props: {
  label: string;
  value: Vec2;
  min?: Optional<number>;
  integer?: Optional<boolean>;
  commit: (next: Vec2) => void;
}): JSX.Element {
  return (
    <PropertyRow label={props.label}>
      <div class="icicle-vfx-pair">
        <NumberField
          label={m().vfx.minValue}
          value={props.value[0]}
          min={props.min}
          integer={props.integer}
          commit={(a) => props.commit([a, Math.max(a, props.value[1])])}
        />
        <NumberField
          label={m().vfx.maxValue}
          value={props.value[1]}
          min={props.min}
          integer={props.integer}
          commit={(b) => props.commit([Math.min(props.value[0], b), b])}
        />
      </div>
    </PropertyRow>
  );
}

function SpawnStageInspector(props: {
  doc: VfxDoc;
  emitterIndex: number;
  emitter: VfxEmitterDoc;
  onUpdate: (fn: (em: VfxEmitterDoc) => VfxEmitterDoc) => void;
  onDisconnect: () => void;
}): JSX.Element {
  const sub = () => props.emitter.spawn.subEmitter;
  const sourceName = () => {
    const s = sub();
    return s !== undefined ? (props.doc.emitters[s.source]?.name ?? `#${s.source}`) : "";
  };
  return (
    <>
      <PropertyRow label={m().vfx.spawnRate}>
        <NumberField
          label={m().vfx.spawnRate}
          min={0}
          value={props.emitter.spawn.rate}
          commit={(rate) => props.onUpdate((e) => ({ ...e, spawn: { ...e.spawn, rate } }))}
        />
      </PropertyRow>

      <Show when={sub()}>
        {(s) => (
          <div class="icicle-vfx-burst-card">
            <div class="icicle-vfx-section-header">
              <span>{m().vfx.subEmitterFrom({ name: sourceName(), trigger: s().trigger })}</span>
              <IconButton label={m().vfx.subEmitterUnlink} onClick={props.onDisconnect}>
                <Unlink />
              </IconButton>
            </div>
            <PropertyRow label={m().vfx.subEmitterTrigger}>
              <Select
                label={m().vfx.subEmitterTrigger}
                translate="no"
                value={s().trigger}
                onChange={(trigger) =>
                  props.onUpdate((e) => ({
                    ...e,
                    spawn: {
                      ...e.spawn,
                      subEmitter: { ...s(), trigger: trigger as VfxSubEmitterTrigger },
                    },
                  }))
                }
              >
                <For each={VFX_SUB_TRIGGERS}>{(t) => <option value={t}>{t}</option>}</For>
              </Select>
            </PropertyRow>
            <PropertyRow label={m().vfx.subEmitterCount}>
              <NumberField
                label={m().vfx.subEmitterCount}
                integer
                min={1}
                max={1024}
                value={s().count}
                commit={(count) =>
                  props.onUpdate((e) => ({
                    ...e,
                    spawn: { ...e.spawn, subEmitter: { ...s(), count } },
                  }))
                }
              />
            </PropertyRow>
            <PropertyRow label={m().vfx.subEmitterInheritVelocity}>
              <NumberField
                label={m().vfx.subEmitterInheritVelocity}
                min={0}
                max={10}
                value={s().inheritVelocity}
                commit={(inheritVelocity) =>
                  props.onUpdate((e) => ({
                    ...e,
                    spawn: { ...e.spawn, subEmitter: { ...s(), inheritVelocity } },
                  }))
                }
              />
            </PropertyRow>
            <PropertyRow label={m().vfx.subEmitterInheritColor}>
              <Checkbox
                label={m().vfx.subEmitterInheritColor}
                checked={s().inheritColor}
                onChange={(inheritColor) =>
                  props.onUpdate((e) => ({
                    ...e,
                    spawn: { ...e.spawn, subEmitter: { ...s(), inheritColor } },
                  }))
                }
              />
            </PropertyRow>
          </div>
        )}
      </Show>

      <div class="icicle-vfx-section-header">
        <span>{m().vfx.bursts}</span>
        <Button
          onClick={() =>
            props.onUpdate((e) => ({
              ...e,
              spawn: {
                ...e.spawn,
                bursts: [...e.spawn.bursts, { time: 0, count: 10, cycles: 1, interval: 0 }],
              },
            }))
          }
        >
          <Plus />
          {m().vfx.addBurst}
        </Button>
      </div>
      <For each={props.emitter.spawn.bursts}>
        {(burst, idx) => (
          <div class="icicle-vfx-burst-card">
            <div class="icicle-vfx-section-header">
              <span translate="no">{`#${idx() + 1}`}</span>
              <IconButton
                label={m().vfx.removeBurst}
                onClick={() =>
                  props.onUpdate((e) => ({
                    ...e,
                    spawn: { ...e.spawn, bursts: e.spawn.bursts.filter((_, i) => i !== idx()) },
                  }))
                }
              >
                <Trash2 />
              </IconButton>
            </div>
            <PropertyRow label={m().vfx.burstTime}>
              <NumberField
                label={m().vfx.burstTime}
                min={0}
                value={burst.time}
                commit={(time) =>
                  props.onUpdate((e) => ({
                    ...e,
                    spawn: {
                      ...e.spawn,
                      bursts: e.spawn.bursts.map((b, i) => (i === idx() ? { ...b, time } : b)),
                    },
                  }))
                }
              />
            </PropertyRow>
            <PropertyRow label={m().vfx.burstCount}>
              <NumberField
                label={m().vfx.burstCount}
                integer
                min={0}
                max={MAX_VFX_CAPACITY}
                value={burst.count}
                commit={(count) =>
                  props.onUpdate((e) => ({
                    ...e,
                    spawn: {
                      ...e.spawn,
                      bursts: e.spawn.bursts.map((b, i) => (i === idx() ? { ...b, count } : b)),
                    },
                  }))
                }
              />
            </PropertyRow>
            <PropertyRow label={m().vfx.burstCycles}>
              <NumberField
                label={m().vfx.burstCycles}
                integer
                min={0}
                value={burst.cycles}
                commit={(cycles) =>
                  props.onUpdate((e) => ({
                    ...e,
                    spawn: {
                      ...e.spawn,
                      bursts: e.spawn.bursts.map((b, i) => (i === idx() ? { ...b, cycles } : b)),
                    },
                  }))
                }
              />
            </PropertyRow>
            <PropertyRow label={m().vfx.burstInterval}>
              <NumberField
                label={m().vfx.burstInterval}
                min={0}
                value={burst.interval}
                commit={(interval) =>
                  props.onUpdate((e) => ({
                    ...e,
                    spawn: {
                      ...e.spawn,
                      bursts: e.spawn.bursts.map((b, i) => (i === idx() ? { ...b, interval } : b)),
                    },
                  }))
                }
              />
            </PropertyRow>
          </div>
        )}
      </For>
    </>
  );
}

function ShapeStageInspector(props: {
  emitter: VfxEmitterDoc;
  onUpdate: (fn: (em: VfxEmitterDoc) => VfxEmitterDoc) => void;
}): JSX.Element {
  const sh = () => props.emitter.shape;
  const setVec = (key: "halfExtents" | "offset", i: number, v: number) =>
    props.onUpdate((e) => {
      const next = [...e.shape[key]] as [number, number, number];
      next[i] = v;
      return { ...e, shape: { ...e.shape, [key]: next as Vec3 } };
    });

  return (
    <>
      <PropertyRow label={m().vfx.shapeKind}>
        <Select
          label={m().vfx.shapeKind}
          translate="no"
          value={sh().kind}
          onChange={(v) =>
            props.onUpdate((e) => ({ ...e, shape: { ...e.shape, kind: v as VfxShapeKind } }))
          }
        >
          <For each={VFX_SHAPE_KINDS}>{(k) => <option value={k}>{k}</option>}</For>
        </Select>
      </PropertyRow>
      <PropertyRow label={m().vfx.radius}>
        <NumberField
          label={m().vfx.radius}
          min={0}
          value={sh().radius}
          commit={(radius) => props.onUpdate((e) => ({ ...e, shape: { ...e.shape, radius } }))}
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.angle}>
        <SliderField
          label={m().vfx.angle}
          sliderLabel={m().vfx.angle}
          value={sh().angle}
          min={0}
          max={Math.PI}
          slider={{ min: 0, max: Math.PI, step: 0.01 }}
          commit={(angle) => props.onUpdate((e) => ({ ...e, shape: { ...e.shape, angle } }))}
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.thickness}>
        <SliderField
          label={m().vfx.thickness}
          sliderLabel={m().vfx.thickness}
          value={sh().thickness}
          min={0}
          max={1}
          slider={{ min: 0, max: 1, step: 0.01 }}
          commit={(thickness) =>
            props.onUpdate((e) => ({ ...e, shape: { ...e.shape, thickness } }))
          }
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.halfExtents}>
        <VectorField
          label={m().vfx.halfExtents}
          value={sh().halfExtents}
          min={0}
          commit={(i, v) => setVec("halfExtents", i, v)}
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.offset}>
        <VectorField
          label={m().vfx.offset}
          value={sh().offset}
          commit={(i, v) => setVec("offset", i, v)}
        />
      </PropertyRow>
    </>
  );
}

function InitStageInspector(props: {
  emitter: VfxEmitterDoc;
  onUpdate: (fn: (em: VfxEmitterDoc) => VfxEmitterDoc) => void;
}): JSX.Element {
  const ini = () => props.emitter.init;
  return (
    <>
      <RangePair
        label={m().vfx.lifetime}
        value={ini().lifetime}
        min={0.01}
        commit={(lifetime) => props.onUpdate((e) => ({ ...e, init: { ...e.init, lifetime } }))}
      />
      <RangePair
        label={m().vfx.speed}
        value={ini().speed}
        commit={(speed) => props.onUpdate((e) => ({ ...e, init: { ...e.init, speed } }))}
      />
      <PropertyRow label={m().vfx.velocityBias}>
        <VectorField
          label={m().vfx.velocityBias}
          value={ini().velocityBias}
          commit={(i, v) =>
            props.onUpdate((e) => {
              const next = [...e.init.velocityBias] as [number, number, number];
              next[i] = v;
              return { ...e, init: { ...e.init, velocityBias: next } };
            })
          }
        />
      </PropertyRow>
      <RangePair
        label={m().vfx.size}
        value={ini().size}
        min={0}
        commit={(size) => props.onUpdate((e) => ({ ...e, init: { ...e.init, size } }))}
      />
      <RangePair
        label={m().vfx.rotation}
        value={ini().rotation}
        commit={(rotation) => props.onUpdate((e) => ({ ...e, init: { ...e.init, rotation } }))}
      />
      <RangePair
        label={m().vfx.angularVelocity}
        value={ini().angularVelocity}
        commit={(angularVelocity) =>
          props.onUpdate((e) => ({ ...e, init: { ...e.init, angularVelocity } }))
        }
      />
      <PropertyRow label={m().vfx.color}>
        <ColorField
          label={m().vfx.color}
          value={ini().color}
          storage={LINEAR_RGBA}
          commit={(c) =>
            props.onUpdate((e) => ({
              ...e,
              init: { ...e.init, color: [c[0] ?? 1, c[1] ?? 1, c[2] ?? 1, c[3] ?? 1] },
            }))
          }
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.useColorB}>
        <Checkbox
          label={m().vfx.useColorB}
          checked={ini().colorB !== undefined}
          onChange={(enabled) =>
            props.onUpdate((e) => {
              if (enabled) return { ...e, init: { ...e.init, colorB: [...e.init.color] } };
              const { colorB: _removed, ...rest } = e.init;
              return { ...e, init: rest };
            })
          }
        />
      </PropertyRow>
      <Show when={ini().colorB}>
        {(cb) => (
          <PropertyRow label={m().vfx.colorB}>
            <ColorField
              label={m().vfx.colorB}
              value={cb()}
              storage={LINEAR_RGBA}
              commit={(c) =>
                props.onUpdate((e) => ({
                  ...e,
                  init: { ...e.init, colorB: [c[0] ?? 1, c[1] ?? 1, c[2] ?? 1, c[3] ?? 1] },
                }))
              }
            />
          </PropertyRow>
        )}
      </Show>
      <RangePair
        label={m().vfx.flipbookFrame}
        value={ini().flipbookFrame}
        min={0}
        integer
        commit={(flipbookFrame) =>
          props.onUpdate((e) => ({ ...e, init: { ...e.init, flipbookFrame } }))
        }
      />
    </>
  );
}

function OutgoingSubEmitterRow(props: {
  doc: VfxDoc;
  emitterIndex: number;
  trigger: VfxSubEmitterTrigger;
  onLink: (toEmitter: number) => void;
  onDisconnect: (childIndex: number) => void;
}): JSX.Element {
  const linkedIndex = () =>
    props.doc.emitters.findIndex(
      (em) =>
        em.spawn.subEmitter?.source === props.emitterIndex &&
        em.spawn.subEmitter.trigger === props.trigger,
    );
  return (
    <PropertyRow label={m().vfx.subEmitterTarget}>
      <Select
        label={m().vfx.subEmitterTarget}
        value={linkedIndex() >= 0 ? String(linkedIndex()) : ""}
        onChange={(raw) => {
          const cur = linkedIndex();
          if (raw === "") {
            if (cur >= 0) props.onDisconnect(cur);
            return;
          }
          const target = Number(raw);
          if (Number.isInteger(target)) props.onLink(target);
        }}
      >
        <option value="">{m().vfx.subEmitterNone}</option>
        <For each={props.doc.emitters}>
          {(candidate, i) => (
            <Show when={i() !== props.emitterIndex}>
              <option
                value={String(i())}
                translate="no"
                disabled={!canConnectSubEmitter(props.doc, props.emitterIndex, i())}
              >
                {candidate.name}
              </option>
            </Show>
          )}
        </For>
      </Select>
    </PropertyRow>
  );
}

function UpdateStageInspector(props: {
  doc: VfxDoc;
  emitterIndex: number;
  emitter: VfxEmitterDoc;
  onUpdate: (fn: (em: VfxEmitterDoc) => VfxEmitterDoc) => void;
  onLink: (toEmitter: number) => void;
  onDisconnect: (childIndex: number) => void;
}): JSX.Element {
  const up = () => props.emitter.update;
  return (
    <>
      <PropertyRow label={m().vfx.gravity}>
        <VectorField
          label={m().vfx.gravity}
          value={up().gravity}
          commit={(i, v) =>
            props.onUpdate((e) => {
              const next = [...e.update.gravity] as [number, number, number];
              next[i] = v;
              return { ...e, update: { ...e.update, gravity: next } };
            })
          }
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.drag}>
        <NumberField
          label={m().vfx.drag}
          min={0}
          value={up().drag}
          commit={(drag) => props.onUpdate((e) => ({ ...e, update: { ...e.update, drag } }))}
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.alignToVelocity}>
        <Checkbox
          label={m().vfx.alignToVelocity}
          checked={up().alignToVelocity}
          onChange={(alignToVelocity) =>
            props.onUpdate((e) => ({ ...e, update: { ...e.update, alignToVelocity } }))
          }
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.flipbookFps}>
        <NumberField
          label={m().vfx.flipbookFps}
          min={0}
          value={up().flipbookFps}
          commit={(flipbookFps) =>
            props.onUpdate((e) => ({ ...e, update: { ...e.update, flipbookFps } }))
          }
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.flipbookCycles}>
        <NumberField
          label={m().vfx.flipbookCycles}
          min={0}
          value={up().flipbookCycles}
          commit={(flipbookCycles) =>
            props.onUpdate((e) => ({ ...e, update: { ...e.update, flipbookCycles } }))
          }
        />
      </PropertyRow>

      <div class="icicle-vfx-section-header">
        <span>{m().vfx.turbulence}</span>
      </div>
      <PropertyRow label={m().vfx.turbulenceStrength}>
        <NumberField
          label={m().vfx.turbulenceStrength}
          min={0}
          value={up().turbulence.strength}
          commit={(strength) =>
            props.onUpdate((e) => ({
              ...e,
              update: { ...e.update, turbulence: { ...e.update.turbulence, strength } },
            }))
          }
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.turbulenceFrequency}>
        <NumberField
          label={m().vfx.turbulenceFrequency}
          min={0.01}
          value={up().turbulence.frequency}
          commit={(frequency) =>
            props.onUpdate((e) => ({
              ...e,
              update: { ...e.update, turbulence: { ...e.update.turbulence, frequency } },
            }))
          }
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.turbulenceScrollSpeed}>
        <NumberField
          label={m().vfx.turbulenceScrollSpeed}
          value={up().turbulence.scrollSpeed}
          commit={(scrollSpeed) =>
            props.onUpdate((e) => ({
              ...e,
              update: { ...e.update, turbulence: { ...e.update.turbulence, scrollSpeed } },
            }))
          }
        />
      </PropertyRow>

      <div class="icicle-vfx-section-header">
        <span>{m().vfx.localForce}</span>
      </div>
      <PropertyRow label={m().vfx.localForceKind}>
        <Select
          label={m().vfx.localForceKind}
          translate="no"
          value={up().localForce.kind}
          onChange={(v) =>
            props.onUpdate((e) => ({
              ...e,
              update: {
                ...e.update,
                localForce: { ...e.update.localForce, kind: v as VfxLocalForceKind },
              },
            }))
          }
        >
          <For each={VFX_LOCAL_FORCE_KINDS}>{(k) => <option value={k}>{k}</option>}</For>
        </Select>
      </PropertyRow>
      <Show when={up().localForce.kind !== "none"}>
        <PropertyRow label={m().vfx.localForceCenter}>
          <VectorField
            label={m().vfx.localForceCenter}
            value={up().localForce.center}
            commit={(i, v) =>
              props.onUpdate((e) => {
                const next = [...e.update.localForce.center] as [number, number, number];
                next[i] = v;
                return {
                  ...e,
                  update: { ...e.update, localForce: { ...e.update.localForce, center: next } },
                };
              })
            }
          />
        </PropertyRow>
        <PropertyRow label={m().vfx.localForceAxis}>
          <VectorField
            label={m().vfx.localForceAxis}
            value={up().localForce.axis}
            commit={(i, v) =>
              props.onUpdate((e) => {
                const next = [...e.update.localForce.axis] as [number, number, number];
                next[i] = v;
                return {
                  ...e,
                  update: { ...e.update, localForce: { ...e.update.localForce, axis: next } },
                };
              })
            }
          />
        </PropertyRow>
        <PropertyRow label={m().vfx.localForceStrength}>
          <NumberField
            label={m().vfx.localForceStrength}
            value={up().localForce.strength}
            commit={(strength) =>
              props.onUpdate((e) => ({
                ...e,
                update: { ...e.update, localForce: { ...e.update.localForce, strength } },
              }))
            }
          />
        </PropertyRow>
        <PropertyRow label={m().vfx.localForceFalloff}>
          <NumberField
            label={m().vfx.localForceFalloff}
            min={0}
            max={4}
            value={up().localForce.falloff}
            commit={(falloff) =>
              props.onUpdate((e) => ({
                ...e,
                update: { ...e.update, localForce: { ...e.update.localForce, falloff } },
              }))
            }
          />
        </PropertyRow>
      </Show>

      <div class="icicle-vfx-section-header">
        <span>{m().vfx.sizeOverLife}</span>
        <Button
          disabled={up().sizeOverLife.length >= MAX_VFX_CURVE_STOPS}
          onClick={() =>
            props.onUpdate((e) => ({
              ...e,
              update: { ...e.update, sizeOverLife: addSizeStop(e.update.sizeOverLife) },
            }))
          }
        >
          <Plus />
          {m().vfx.addStop}
        </Button>
      </div>
      <svg
        class="icicle-vfx-curve-svg"
        viewBox="0 0 100 64"
        preserveAspectRatio="none"
        aria-hidden="true"
      >
        <polyline
          fill="none"
          stroke="var(--accent-fg)"
          stroke-width="2"
          points={sizePolylinePoints(up().sizeOverLife)}
        />
      </svg>
      <For each={up().sizeOverLife}>
        {(stop, idx) => (
          <div class="icicle-vfx-stop-row">
            <NumberField
              label={m().vfx.stopTime}
              min={0}
              max={1}
              step={0.05}
              value={stop[0]}
              commit={(t) =>
                props.onUpdate((e) => ({
                  ...e,
                  update: {
                    ...e.update,
                    sizeOverLife: updateSizeStop(e.update.sizeOverLife, idx(), t, stop[1]),
                  },
                }))
              }
            />
            <NumberField
              label={m().vfx.stopValue}
              min={0}
              step={0.05}
              value={stop[1]}
              commit={(val) =>
                props.onUpdate((e) => ({
                  ...e,
                  update: {
                    ...e.update,
                    sizeOverLife: updateSizeStop(e.update.sizeOverLife, idx(), stop[0], val),
                  },
                }))
              }
            />
            <IconButton
              label={m().vfx.removeStop}
              onClick={() =>
                props.onUpdate((e) => ({
                  ...e,
                  update: {
                    ...e.update,
                    sizeOverLife: removeSizeStop(e.update.sizeOverLife, idx()),
                  },
                }))
              }
            >
              <Trash2 />
            </IconButton>
          </div>
        )}
      </For>

      <div class="icicle-vfx-section-header">
        <span>{m().vfx.colorOverLife}</span>
        <Button
          disabled={up().colorOverLife.length >= MAX_VFX_CURVE_STOPS}
          onClick={() =>
            props.onUpdate((e) => ({
              ...e,
              update: { ...e.update, colorOverLife: addColorStop(e.update.colorOverLife) },
            }))
          }
        >
          <Plus />
          {m().vfx.addStop}
        </Button>
      </div>
      <div
        class="icicle-vfx-gradient-bar"
        style={{ background: gradientCss(up().colorOverLife) }}
      />
      <For each={up().colorOverLife}>
        {(stop, idx) => (
          <div class="icicle-vfx-stop-row">
            <NumberField
              label={m().vfx.stopTime}
              min={0}
              max={1}
              step={0.05}
              value={stop[0]}
              commit={(t) =>
                props.onUpdate((e) => ({
                  ...e,
                  update: {
                    ...e.update,
                    colorOverLife: updateColorStop(e.update.colorOverLife, idx(), t, [
                      stop[1],
                      stop[2],
                      stop[3],
                      stop[4],
                    ]),
                  },
                }))
              }
            />
            <ColorField
              label={m().vfx.color}
              value={[stop[1], stop[2], stop[3], stop[4]]}
              storage={LINEAR_RGBA}
              commit={(c) =>
                props.onUpdate((e) => ({
                  ...e,
                  update: {
                    ...e.update,
                    colorOverLife: updateColorStop(e.update.colorOverLife, idx(), stop[0], [
                      c[0] ?? 1,
                      c[1] ?? 1,
                      c[2] ?? 1,
                      c[3] ?? 1,
                    ] as Vec4),
                  },
                }))
              }
            />
            <IconButton
              label={m().vfx.removeStop}
              onClick={() =>
                props.onUpdate((e) => ({
                  ...e,
                  update: {
                    ...e.update,
                    colorOverLife: removeColorStop(e.update.colorOverLife, idx()),
                  },
                }))
              }
            >
              <Trash2 />
            </IconButton>
          </div>
        )}
      </For>

      <OutgoingSubEmitterRow
        doc={props.doc}
        emitterIndex={props.emitterIndex}
        trigger="onDeath"
        onLink={props.onLink}
        onDisconnect={props.onDisconnect}
      />
    </>
  );
}

function CollisionStageInspector(props: {
  doc: VfxDoc;
  emitterIndex: number;
  emitter: VfxEmitterDoc;
  onUpdate: (fn: (em: VfxEmitterDoc) => VfxEmitterDoc) => void;
  onLink: (toEmitter: number) => void;
  onDisconnect: (childIndex: number) => void;
}): JSX.Element {
  const col = () => props.emitter.update.collision;
  const setCol = (patch: Partial<VfxEmitterDoc["update"]["collision"]>) =>
    props.onUpdate((e) => ({
      ...e,
      update: { ...e.update, collision: { ...e.update.collision, ...patch } },
    }));

  return (
    <>
      <PropertyRow label={m().vfx.collisionMode}>
        <Select
          label={m().vfx.collisionMode}
          translate="no"
          value={col().mode}
          onChange={(v) => setCol({ mode: v as VfxCollisionMode })}
        >
          <For each={VFX_COLLISION_MODES}>{(mode) => <option value={mode}>{mode}</option>}</For>
        </Select>
      </PropertyRow>
      <Show when={col().mode === "plane"}>
        <PropertyRow label={m().vfx.planeNormal}>
          <VectorField
            label={m().vfx.planeNormal}
            value={col().planeNormal}
            commit={(i, v) => {
              const next = [...col().planeNormal] as [number, number, number];
              next[i] = v;
              setCol({ planeNormal: next });
            }}
          />
        </PropertyRow>
        <PropertyRow label={m().vfx.planeDistance}>
          <NumberField
            label={m().vfx.planeDistance}
            value={col().planeDistance}
            commit={(planeDistance) => setCol({ planeDistance })}
          />
        </PropertyRow>
      </Show>
      <PropertyRow label={m().vfx.bounce}>
        <SliderField
          label={m().vfx.bounce}
          sliderLabel={m().vfx.bounce}
          value={col().bounce}
          min={0}
          max={1}
          slider={{ min: 0, max: 1, step: 0.01 }}
          commit={(bounce) => setCol({ bounce })}
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.friction}>
        <SliderField
          label={m().vfx.friction}
          sliderLabel={m().vfx.friction}
          value={col().friction}
          min={0}
          max={1}
          slider={{ min: 0, max: 1, step: 0.01 }}
          commit={(friction) => setCol({ friction })}
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.killOnHit}>
        <Checkbox
          label={m().vfx.killOnHit}
          checked={col().killOnHit}
          onChange={(killOnHit) => setCol({ killOnHit })}
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.collisionThickness}>
        <NumberField
          label={m().vfx.collisionThickness}
          min={0}
          value={col().thickness}
          commit={(thickness) => setCol({ thickness })}
        />
      </PropertyRow>
      <OutgoingSubEmitterRow
        doc={props.doc}
        emitterIndex={props.emitterIndex}
        trigger="onCollision"
        onLink={props.onLink}
        onDisconnect={props.onDisconnect}
      />
    </>
  );
}

function RenderStageInspector(props: {
  emitter: VfxEmitterDoc;
  onUpdate: (fn: (em: VfxEmitterDoc) => VfxEmitterDoc) => void;
}): JSX.Element {
  const rn = () => props.emitter.render;
  const setRn = (patch: Partial<VfxEmitterDoc["render"]>) =>
    props.onUpdate((e) => ({ ...e, render: { ...e.render, ...patch } }));
  const ribbon = () => rn().ribbon ?? defaultRibbonDoc();

  return (
    <>
      <PropertyRow label={m().vfx.renderMode}>
        <Select
          label={m().vfx.renderMode}
          translate="no"
          value={rn().mode}
          onChange={(v) => {
            const mode = v as VfxRenderMode;
            setRn({
              mode,
              ...(mode === "ribbon" && !rn().ribbon ? { ribbon: defaultRibbonDoc() } : {}),
            });
          }}
        >
          <For each={VFX_RENDER_MODES}>{(mode) => <option value={mode}>{mode}</option>}</For>
        </Select>
      </PropertyRow>
      <PropertyRow label={m().vfx.blendMode}>
        <Select
          label={m().vfx.blendMode}
          translate="no"
          value={rn().blend}
          onChange={(v) => setRn({ blend: v as VfxBlendMode })}
        >
          <For each={VFX_BLEND_MODES}>{(b) => <option value={b}>{b}</option>}</For>
        </Select>
      </PropertyRow>
      <PropertyRow label={m().vfx.sortMode}>
        <Select
          label={m().vfx.sortMode}
          translate="no"
          value={rn().sortMode}
          onChange={(v) => setRn({ sortMode: v as VfxSortMode })}
        >
          <For each={VFX_SORT_MODES}>{(s) => <option value={s}>{s}</option>}</For>
        </Select>
      </PropertyRow>
      <PropertyRow label={m().vfx.softParticleFade}>
        <NumberField
          label={m().vfx.softParticleFade}
          min={0}
          value={rn().softParticleFade}
          commit={(softParticleFade) => setRn({ softParticleFade })}
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.lit}>
        <Checkbox label={m().vfx.lit} checked={rn().lit} onChange={(lit) => setRn({ lit })} />
      </PropertyRow>
      <PropertyRow label={m().vfx.castShadow}>
        <Checkbox
          label={m().vfx.castShadow}
          checked={rn().castShadow}
          onChange={(castShadow) => setRn({ castShadow })}
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.texture}>
        <input
          class="icicle-input"
          type="text"
          translate="no"
          aria-label={m().vfx.texture}
          value={rn().texture ?? ""}
          onChange={(e) => {
            const v = e.currentTarget.value.trim();
            setRn({ texture: v.length > 0 ? v : undefined });
          }}
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.flipbookGrid}>
        <VectorField
          label={m().vfx.flipbookGrid}
          integer
          min={1}
          value={rn().flipbook}
          commit={(i, v) => {
            const next: [number, number] = [...rn().flipbook];
            next[i] = v;
            setRn({ flipbook: next });
          }}
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.velocityStretch}>
        <NumberField
          label={m().vfx.velocityStretch}
          min={0}
          value={rn().velocityStretch}
          commit={(velocityStretch) => setRn({ velocityStretch })}
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.minStretchLength}>
        <NumberField
          label={m().vfx.minStretchLength}
          min={0}
          value={rn().minStretchLength}
          commit={(minStretchLength) => setRn({ minStretchLength })}
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.mesh}>
        <input
          class="icicle-input"
          type="text"
          translate="no"
          aria-label={m().vfx.mesh}
          value={rn().mesh ?? ""}
          onChange={(e) => {
            const v = e.currentTarget.value.trim();
            setRn({ mesh: v.length > 0 ? v : undefined });
          }}
        />
      </PropertyRow>
      <Show when={rn().mode === "ribbon"}>
        <PropertyRow label={m().vfx.ribbonWidth}>
          <NumberField
            label={m().vfx.ribbonWidth}
            min={0.01}
            value={ribbon().width}
            commit={(width) => setRn({ ribbon: { ...ribbon(), width } })}
          />
        </PropertyRow>
        <PropertyRow label={m().vfx.ribbonUvMode}>
          <Select
            label={m().vfx.ribbonUvMode}
            translate="no"
            value={ribbon().uvMode}
            onChange={(v) => setRn({ ribbon: { ...ribbon(), uvMode: v as VfxRibbonUvMode } })}
          >
            <For each={VFX_RIBBON_UV_MODES}>{(mode) => <option value={mode}>{mode}</option>}</For>
          </Select>
        </PropertyRow>
        <PropertyRow label={m().vfx.ribbonUvTileLength}>
          <NumberField
            label={m().vfx.ribbonUvTileLength}
            min={0.01}
            value={ribbon().uvTileLength}
            commit={(uvTileLength) => setRn({ ribbon: { ...ribbon(), uvTileLength } })}
          />
        </PropertyRow>
        <PropertyRow label={m().vfx.ribbonMinVertexDistance}>
          <NumberField
            label={m().vfx.ribbonMinVertexDistance}
            min={0}
            value={ribbon().minVertexDistance}
            commit={(minVertexDistance) => setRn({ ribbon: { ...ribbon(), minVertexDistance } })}
          />
        </PropertyRow>
      </Show>
    </>
  );
}
