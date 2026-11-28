import type { Nullable, Optional } from "@icicle-engine/core/protocol-client";
import type { JSX } from "@solidjs/web";
import { createEffect, createMemo, createSignal, For, onCleanup, onSettled, Show } from "solid-js";
import type { Session } from "./app-sessions.ts";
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
  Zap,
  ZoomIn,
  ZoomOut,
} from "./theme/icons.ts";
import { Banner } from "./ui/banner.tsx";
import { Button, IconButton } from "./ui/button.tsx";
import { EmptyState } from "./ui/empty-state.tsx";
import { NumberField } from "./ui/number-field.tsx";
import { Select } from "./ui/select.tsx";
import { type VfxEditor, vfxEditor, vfxPreview, vfxWorkspaceOf } from "./vfx-editor.ts";
import {
  addEmitter,
  computeDefaultGraphLayout,
  connectSubEmitter,
  disconnectSubEmitter,
  duplicateEmitter,
  edgeBezierPath,
  fitViewTransform,
  graphBounds,
  MAX_VFX_EMITTERS,
  moveNode,
  NODE_HEIGHT,
  NODE_WIDTH,
  nodeIdOf,
  removeEmitter,
  updateEmitter,
  type VfxDoc,
  type VfxEmitterDoc,
  type VfxNode,
  type VfxPoint,
  type VfxStageKind,
  type VfxSubEmitterTrigger,
} from "./vfx-graph.ts";
import { VfxStageInspector } from "./vfx-inspector.tsx";
import "./vfx-panel.css";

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
      return {
        text: m().vfx.summaryLifetime({ min: em.init.lifetime[0], max: em.init.lifetime[1] }),
        data: false,
      };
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

/** Attaches window pointermove/pointerup listeners for a single drag gesture. */
function trackDrag(
  win: Nullable<Window>,
  onMove: (e: PointerEvent) => void,
  onEnd?: (e: PointerEvent) => void,
): void {
  if (!win) return;
  const up = (e: PointerEvent) => {
    win.removeEventListener("pointermove", onMove);
    win.removeEventListener("pointerup", up);
    onEnd?.(e);
  };
  win.addEventListener("pointermove", onMove);
  win.addEventListener("pointerup", up);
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
  readonly from: VfxPoint;
  readonly to: VfxPoint;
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
    if (d) applyEdit(updateEmitter(d, index, fn));
  };

  const replaceLink = (
    fromEmitter: number,
    prevChild: Optional<number>,
    nextTarget: Optional<number>,
    trigger: VfxSubEmitterTrigger,
  ) => {
    const d = editor.doc();
    if (!d) return;
    const base = prevChild !== undefined ? disconnectSubEmitter(d, prevChild) : d;
    if (nextTarget === undefined) {
      applyEdit(base);
      return;
    }
    const res = connectSubEmitter(base, fromEmitter, nextTarget, trigger);
    if (!res) {
      setCycleError(true);
      return;
    }
    setCycleError(false);
    editor.edit(res.doc);
    setSelectedEmitter(res.fromIndex);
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
    return { x: (clientX - rect.left - p.x) / s, y: (clientY - rect.top - p.y) / s };
  };

  const handleWheel = (event: WheelEvent) => {
    event.preventDefault();
    const rect = canvasEl.getBoundingClientRect();
    const mx = event.clientX - rect.left;
    const my = event.clientY - rect.top;
    const oldScale = zoom();
    const nextScale = Math.min(2, Math.max(0.25, oldScale * (event.deltaY < 0 ? 1.12 : 1 / 1.12)));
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
    trackDrag(
      canvasEl.ownerDocument.defaultView,
      (e) => setPan({ x: origin.x + (e.clientX - startX), y: origin.y + (e.clientY - startY) }),
      () => setPanning(false),
    );
  };

  const startNodeDrag = (node: VfxNode, event: PointerEvent) => {
    if (event.button !== 0) return;
    if ((event.target as Nullable<HTMLElement>)?.closest("[data-port-out], [data-port-in]")) return;
    event.stopPropagation();
    setSelectedEmitter(node.emitterIndex);
    setSelectedStage(node.stage);
    const startX = event.clientX;
    const startY = event.clientY;
    const basePos = { x: node.x, y: node.y };
    let moved = false;
    trackDrag(canvasEl.ownerDocument.defaultView, (e) => {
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
    });
  };

  const startWireDrag = (node: VfxNode, trigger: VfxSubEmitterTrigger, event: PointerEvent) => {
    if (event.button !== 0) return;
    event.preventDefault();
    event.stopPropagation();
    const from: VfxPoint = { x: node.x + node.width / 2, y: node.y + node.height };
    setWireDraft({ fromEmitter: node.emitterIndex, trigger, from, to: from });
    trackDrag(
      canvasEl.ownerDocument.defaultView,
      (e) => {
        setWireDraft({
          fromEmitter: node.emitterIndex,
          trigger,
          from,
          to: screenToGraph(e.clientX, e.clientY),
        });
      },
      (e) => {
        const draft = wireDraft();
        setWireDraft(undefined);
        if (!draft) return;
        const el = canvasEl.ownerDocument.elementFromPoint(e.clientX, e.clientY);
        const spawnNode = el?.closest<HTMLElement>('[data-stage="spawn"][data-emitter-index]');
        if (!spawnNode) return;
        const toEmitter = Number(spawnNode.dataset.emitterIndex);
        if (Number.isInteger(toEmitter)) {
          replaceLink(draft.fromEmitter, undefined, toEmitter, draft.trigger);
        }
      },
    );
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
    return m().vfx.statsSummary({ emitters, alive, capacity, kb: s.gpuBytes / 1024 });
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
                style={{ transform: `translate(${pan().x}px, ${pan().y}px) scale(${zoom()})` }}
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
                        d={edgeBezierPath(
                          draft().from.x,
                          draft().from.y,
                          draft().to.x,
                          draft().to.y,
                        )}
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
                        style={{ left: `${spawnPos().x}px`, top: `${spawnPos().y - 34}px` }}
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
                {(em) => (
                  <VfxStageInspector
                    doc={doc()}
                    emitterIndex={selectedEmitter()}
                    emitter={em()}
                    stage={selectedStage()}
                    stageLabel={stageTitle(selectedStage())}
                    onEditDoc={applyEdit}
                    onUpdateEmitter={(fn) => patchEmitter(selectedEmitter(), fn)}
                    onReplaceLink={(prev, next, trigger) =>
                      replaceLink(selectedEmitter(), prev, next, trigger)
                    }
                    onDisconnectSelf={() =>
                      applyEdit(disconnectSubEmitter(doc(), selectedEmitter()))
                    }
                  />
                )}
              </Show>
            )}
          </Show>
        </aside>
      </div>
    </div>
  );
}
