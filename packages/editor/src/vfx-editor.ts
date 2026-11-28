import { IcicleError, type JsonValue, type Optional } from "@icicle-engine/core/protocol-client";
import type { Session } from "./app-sessions.ts";
import { keptWith, state } from "./state.ts";
import { normalizeVfxDoc, serializeVfxDoc, type VfxDoc, type VfxPoint } from "./vfx-graph.ts";

/** Validation issue reported by `asset.preview` for an invalid `.ivfx` edit. */
export interface VfxIssue {
  readonly path: string;
  readonly message: string;
}

/** Per-emitter runtime metrics returned by `particles.stats`. */
export interface VfxEmitterStats {
  readonly name: string;
  readonly capacity: number;
  readonly spawnedLastStep: number;
  readonly alive?: Optional<number>;
  readonly renderMode: string;
  readonly collisionMode: string;
}

/** Per-entity `ParticleSystem` metrics returned by `particles.stats`. */
export interface VfxSystemStats {
  readonly entity: number;
  readonly sceneId?: Optional<string>;
  readonly effect: string;
  readonly playing: boolean;
  readonly time: number;
  readonly emitters: readonly VfxEmitterStats[];
}

/** Summary and per-system particle telemetry returned by `particles.stats`. */
export interface VfxStatsResult {
  readonly systems: number;
  readonly emitters: number;
  readonly totalCapacity: number;
  readonly spawnedLastStep: number;
  readonly gpuBytes: number;
  readonly forceFields: number;
  readonly details: readonly VfxSystemStats[];
}

export interface VfxEditor {
  readonly doc: () => Optional<VfxDoc>;
  readonly error: () => Optional<string>;
  readonly issues: () => readonly VfxIssue[];
  readonly dirty: () => boolean;
  edit(next: VfxDoc): void;
  commit(): Promise<void>;
  undo(): Promise<void>;
  redo(): Promise<void>;
  readonly undoable: () => boolean;
  readonly redoable: () => boolean;
  close(): Promise<void>;
}

export interface VfxWorkspace {
  readonly openPath: () => Optional<string>;
  readonly boundEntity: () => Optional<number>;
  open(path: Optional<string>, entity?: number): void;
  positionsOf(path: string): Readonly<Record<string, VfxPoint>>;
  setPositions(path: string, next: Readonly<Record<string, VfxPoint>>): void;
}

export interface VfxPreviewController {
  readonly playing: () => boolean;
  readonly time: () => number;
  readonly stats: () => Optional<VfxStatsResult>;
  readonly targetEntity: () => Optional<number>;
  play(): Promise<void>;
  pause(): Promise<void>;
  togglePlay(): Promise<void>;
  scrub(time: number): Promise<void>;
  reset(): Promise<void>;
  burst(emitter?: number | string, count?: number): Promise<void>;
  refreshStats(): Promise<void>;
  dispose(): void;
}

interface History {
  readonly done: VfxDoc[];
  readonly undone: VfxDoc[];
}

const histories = keptWith<object, Map<string, History>>(() => new Map());

const workspaces = keptWith<object, VfxWorkspace>(() => {
  const openPath = state<Optional<string>>(undefined);
  const boundEntity = state<Optional<number>>(undefined);
  const positionsByPath = state<ReadonlyMap<string, Readonly<Record<string, VfxPoint>>>>(new Map());
  return {
    openPath: openPath.get,
    boundEntity: boundEntity.get,
    open(path, entity) {
      const switched = path !== openPath.get();
      openPath.set(path);
      if (entity !== undefined) boundEntity.set(entity);
      else if (switched) boundEntity.set(undefined);
    },
    positionsOf(path) {
      return positionsByPath.get().get(path) ?? {};
    },
    setPositions(path, next) {
      const updated = new Map(positionsByPath.get());
      updated.set(path, next);
      positionsByPath.set(updated);
    },
  };
});

/** Session-scoped VFX workspace state that outlives VFX panel remounts and Edit App rebuilds. */
export const vfxWorkspaceOf = (session: Pick<Session, "assets">): VfxWorkspace =>
  workspaces(session.assets);

const canonical = (value: JsonValue): string =>
  JSON.stringify(value, (_, v) =>
    typeof v === "object" && v !== null && !Array.isArray(v)
      ? Object.fromEntries(
          Object.keys(v)
            .sort()
            .filter((k) => v[k] !== null)
            .map((k) => [k, v[k]]),
        )
      : v,
  );

const sameDoc = (a: VfxDoc, b: VfxDoc): boolean =>
  canonical(serializeVfxDoc(a)) === canonical(serializeVfxDoc(b));

/**
 * Edits a `.ivfx` asset in the Edit App: `edit()` updates state immediately and coalesces
 * single-in-flight `asset.preview` calls (also forwarding to Play Apps that requested the asset),
 * while `commit()` writes canonical `.ivfx` via `asset.write` and records per-file undo history.
 */
export function vfxEditor(
  path: string,
  sessions: { readonly edit: Session; readonly others: () => readonly Session[] },
): VfxEditor {
  const { edit: session } = sessions;
  const { client, report } = session;
  const ref = `icicle.vfx:${path}`;
  const doc = state<Optional<VfxDoc>>(undefined);
  const readError = state<Optional<string>>(undefined);
  const loadError = state<Optional<string>>(undefined);
  const issues = state<readonly VfxIssue[]>([]);
  const dirty = state(false);

  const all = histories(session.assets);
  const history = all.get(path) ?? { done: [], undone: [] };
  all.set(path, history);
  const depth = state(0);
  const changedHistory = () => depth.set(depth.get() + 1);

  let closed = false;
  let saved: Optional<VfxDoc>;
  let latest: Optional<VfxDoc>;
  let sent: Optional<VfxDoc>;
  let requested = false;

  let applied = 0;
  const waiting = new Set<() => void>();
  const applies = (generation: number) =>
    new Promise<void>((resolve) => {
      const check = () => {
        if (!closed && applied < generation) return;
        waiting.delete(check);
        resolve();
      };
      waiting.add(check);
      check();
    });

  const others = new WeakMap<Session, Promise<boolean>>();
  const requestedBy = (s: Session) => {
    let asked = others.get(s);
    if (!asked) {
      asked = s.client.call("asset.info", { ref }).then(
        (i) => i.state !== "released",
        () => false,
      );
      others.set(s, asked);
    }
    return asked;
  };

  let pumping = false;
  async function pump(): Promise<void> {
    if (pumping) return;
    pumping = true;
    try {
      while (!closed && latest !== sent) {
        const next = latest;
        if (!next) break;
        sent = next;
        const json = serializeVfxDoc(next);
        let generation: number;
        try {
          ({ generation } = await client.call("asset.preview", { ref, json }));
        } catch (error) {
          if (!(error instanceof IcicleError) || error.kind !== "icicle.invalid_params") {
            throw error;
          }
          const listed = (error.details as Optional<{ issues?: VfxIssue[] }>)?.issues;
          issues.set(listed ?? [{ path: "", message: error.message }]);
          continue;
        }
        issues.set([]);
        for (const s of sessions.others()) {
          if (await requestedBy(s)) s.client.call("asset.preview", { ref, json }).catch(report);
        }
        await applies(generation);
      }
    } catch (error) {
      report(error as Error);
    } finally {
      pumping = false;
    }
  }

  async function write(next: VfxDoc): Promise<void> {
    const { reloaded } = await client.call("asset.write", {
      path,
      json: serializeVfxDoc(next),
    });
    const own = reloaded.find((r) => r.ref === ref);
    if (own) await applies(own.generation);
  }

  async function read(): Promise<Optional<VfxDoc>> {
    try {
      const { json } = await client.call("asset.read", { path });
      readError.set(undefined);
      return normalizeVfxDoc(json);
    } catch (error) {
      if (!(error instanceof IcicleError)) throw error;
      readError.set(error.message);
      return undefined;
    }
  }

  const unsubscribe = Promise.all([
    session.subscribe("asset.changes", ({ events }) => {
      for (const e of events) {
        if (e.ref !== ref || e.event === "renamed") continue;
        applied = Math.max(applied, e.generation);
        if (e.event === "failed") loadError.set(e.error);
        else if (e.event === "loaded" || e.event === "reloaded") loadError.set(undefined);
      }
      for (const check of [...waiting]) check();
    }),
    session.subscribe("asset.file_changes", ({ paths }) => {
      if (paths.includes(path)) changed().catch(report);
    }),
  ]);

  async function changed(): Promise<void> {
    const next = await read();
    if (closed || next === undefined || (saved !== undefined && sameDoc(next, saved))) return;
    saved = next;
    latest = sent = undefined;
    doc.set(next);
    dirty.set(false);
    history.done.length = 0;
    history.undone.length = 0;
    changedHistory();
  }

  const opened = (async () => {
    await unsubscribe;
    const initial = await read();
    if (initial === undefined || closed) return;
    saved = initial;
    doc.set(initial);
    dirty.set(false);
    const before = await client.call("asset.info", { ref }).catch(() => undefined);
    requested = before === undefined || before.state === "released";
    const { generation } = await client.call("asset.load", { ref });
    const now = await client.call("asset.info", { ref });
    if (now.state === "failed") loadError.set(now.error);
    if (now.pending) await applies(generation);
    else applied = Math.max(applied, now.generation);
  })().catch(report);

  async function commit(): Promise<void> {
    await opened;
    const next = latest;
    if (next === undefined || saved === undefined || closed) return;
    latest = sent = undefined;
    if (sameDoc(next, saved)) {
      dirty.set(false);
      return;
    }
    history.done.push(saved);
    history.undone.length = 0;
    changedHistory();
    saved = next;
    dirty.set(false);
    await write(next);
  }

  async function step(from: VfxDoc[], onto: VfxDoc[]): Promise<void> {
    await opened;
    await commit();
    const to = from.pop();
    if (to === undefined || saved === undefined) return;
    onto.push(saved);
    changedHistory();
    saved = to;
    doc.set(to);
    dirty.set(false);
    await write(to);
  }

  return {
    doc: doc.get,
    error: () => readError.get() ?? loadError.get(),
    issues: issues.get,
    dirty: dirty.get,
    edit(next) {
      doc.set(next);
      latest = next;
      dirty.set(saved === undefined || !sameDoc(next, saved));
      void pump();
    },
    commit,
    undo: () => step(history.done, history.undone),
    redo: () => step(history.undone, history.done),
    undoable: () => depth.get() >= 0 && history.done.length > 0,
    redoable: () => depth.get() >= 0 && history.undone.length > 0,
    async close() {
      await opened;
      await commit();
      closed = true;
      for (const check of [...waiting]) check();
      for (const stop of await unsubscribe) stop();
      if (!requested) return;
      const { referrers } = await client.call("asset.referrers", { ref });
      if (referrers.length === 0) await client.call("asset.release", { ref, cascade: true });
    },
  };
}

/** Schedules a browser animation frame for the Editor's preview loop. */
function scheduleFrame(callback: (timeMs: number) => void): Optional<() => void> {
  // biome-ignore lint/style/noRestrictedGlobals: the Editor page's frames drive the VFX preview, not an App's Driver
  if (typeof requestAnimationFrame !== "function") return undefined;
  // biome-ignore lint/style/noRestrictedGlobals: as above
  const id = requestAnimationFrame(callback);
  // biome-ignore lint/style/noRestrictedGlobals: as above
  return () => cancelAnimationFrame(id);
}

const nowMs = (): number => {
  // biome-ignore lint/style/noRestrictedGlobals: the Editor page's clock advances the VFX preview
  return performance.now();
};

interface PreviewReply {
  readonly active: boolean;
  readonly time: number;
  readonly playing: boolean;
}

/**
 * Drives `particles.preview`, `particles.burst`, and `particles.stats` for the VFX panel.
 * While playing in Edit Mode, requests redraw frames via `particles.preview({ entity, playing: true })`
 * (coalesced to one in-flight RPC at a time) so the renderer advances time without double-stepping,
 * and polls GPU stats at ~4 Hz.
 */
export function vfxPreview(
  session: Pick<Session, "client" | "inspect" | "report">,
  getPath: () => Optional<string>,
  getBoundEntity: () => Optional<number>,
): VfxPreviewController {
  const { client, inspect, report } = session;
  const playing = state(false);
  const time = state(0);
  const stats = state<Optional<VfxStatsResult>>(undefined);

  let disposed = false;
  let cancelFrame: Optional<() => void>;
  let lastStatsMs = 0;
  let inFlight = false;

  const targetEntity = (): Optional<number> => {
    const explicit = getBoundEntity();
    if (explicit !== undefined) return explicit;
    const selected = inspect.selected();
    if (selected && "icicle.ParticleSystem" in inspect.components()) {
      return selected.entity;
    }
    const openPath = getPath();
    if (openPath !== undefined) {
      const ref = `icicle.vfx:${openPath}`;
      const match = stats.get()?.details.find((d) => d.effect === ref);
      if (match) return match.entity;
    }
    return undefined;
  };

  const isUnsupported = (error: unknown): boolean =>
    error instanceof IcicleError &&
    (error.kind === "icicle.unknown_method" || error.kind === "icicle.bad_state");

  async function safeCall<T>(run: () => Promise<T>): Promise<Optional<T>> {
    try {
      return await run();
    } catch (error) {
      if (!isUnsupported(error)) report(error as Error);
      return undefined;
    }
  }

  async function refreshStats(): Promise<void> {
    if (disposed) return;
    const entity = targetEntity();
    const result = await safeCall(
      () =>
        client.call("particles.stats", {
          ...(entity !== undefined ? { entity } : {}),
          readback: true,
        }) as Promise<VfxStatsResult>,
    );
    if (!disposed && result !== undefined) stats.set(result);
  }

  function stopLoop(): void {
    cancelFrame?.();
    cancelFrame = undefined;
  }

  function tick(now: number): void {
    if (disposed || !playing.get()) return;
    const entity = targetEntity();
    if (entity === undefined) {
      playing.set(false);
      stopLoop();
      return;
    }
    if (!inFlight) {
      inFlight = true;
      void safeCall(
        () => client.call("particles.preview", { entity, playing: true }) as Promise<PreviewReply>,
      )
        .then((reply) => {
          if (!disposed && reply !== undefined) time.set(reply.time);
        })
        .finally(() => {
          inFlight = false;
        });
    }
    if (now - lastStatsMs >= 250) {
      lastStatsMs = now;
      void refreshStats();
    }
    cancelFrame = scheduleFrame(tick);
  }

  async function play(): Promise<void> {
    const entity = targetEntity();
    if (entity === undefined || disposed) return;
    playing.set(true);
    const reply = await safeCall(
      () => client.call("particles.preview", { entity, playing: true }) as Promise<PreviewReply>,
    );
    if (!disposed && reply !== undefined) time.set(reply.time);
    if (!disposed && playing.get()) {
      lastStatsMs = nowMs();
      stopLoop();
      cancelFrame = scheduleFrame(tick);
    }
  }

  async function pause(): Promise<void> {
    playing.set(false);
    stopLoop();
    const entity = targetEntity();
    if (entity === undefined || disposed) return;
    await safeCall(() => client.call("particles.preview", { entity, playing: false }));
    await refreshStats();
  }

  async function scrub(nextTime: number): Promise<void> {
    const clamped = Math.max(0, nextTime);
    time.set(clamped);
    const entity = targetEntity();
    if (entity === undefined || disposed) return;
    await safeCall(() => client.call("particles.preview", { entity, time: clamped }));
    await refreshStats();
  }

  async function reset(): Promise<void> {
    time.set(0);
    const entity = targetEntity();
    if (entity === undefined || disposed) return;
    await safeCall(() => client.call("particles.preview", { entity, reset: true }));
    await refreshStats();
  }

  async function burst(emitter?: number | string, count = 16): Promise<void> {
    const entity = targetEntity();
    if (entity === undefined || disposed) return;
    await safeCall(() =>
      client.call("particles.burst", {
        entity,
        ...(emitter !== undefined ? { emitter } : {}),
        count: Math.max(1, Math.round(count)),
      }),
    );
    // Request a redraw so the queued burst renders and updates stats immediately while paused.
    await safeCall(() => client.call("particles.preview", { entity }));
    await refreshStats();
  }

  return {
    playing: playing.get,
    time: time.get,
    stats: stats.get,
    targetEntity,
    play,
    pause,
    togglePlay: () => (playing.get() ? pause() : play()),
    scrub,
    reset,
    burst,
    refreshStats,
    dispose() {
      disposed = true;
      stopLoop();
      const wasPlaying = playing.get();
      playing.set(false);
      if (wasPlaying || targetEntity() !== undefined) {
        // Omit `entity` so the renderer clears `preview.active` cleanly.
        void client.call("particles.preview", { playing: false }).catch(() => {});
      }
    },
  };
}
