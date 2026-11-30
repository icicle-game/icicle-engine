import {
  type EntityRef,
  IcicleError,
  type JsonObject,
  type JsonValue,
  type Optional,
  type SchemaValue,
  schema,
} from "@icicle-engine/core";
import {
  composite,
  type IconName,
  icon,
  type UiDragEvent,
  type UiInteractionController,
  type UiNode,
  type UiPointerEvent,
  type UiTree,
  type UiWheelEvent,
  virtualList,
} from "@icicle-engine/ui";
import type { AppSession } from "../app-session.ts";
import type { BuildContext } from "../build-context.ts";
import type { CommandContext, CommandRegistry } from "../commands/registry.ts";
import type { Messages } from "../i18n/en-US/index.ts";
import { verbatim } from "../i18n/pseudo.ts";
import type { Selection } from "../selection/selection.ts";
import type { UndoGesture } from "../undo.ts";
import { type ClipData, deleteKeys, insertKeys, type KeyRef, moveKeys } from "./keys.ts";
import {
  FPS,
  frameAll,
  rulerTicks,
  snap,
  type TimeView,
  timeToX,
  xToTime,
  zoomAt,
} from "./time.ts";

const BODY = "timeline-body";
const RULER = "timeline-ruler";
const TRACKS = "timeline-tracks";
const KIND = "icicle.animationClip:";
const PLAYER = "icicle.AnimationPlayer";
const INSTANCE = "icicle.SceneInstance";
/** Logical pixels of the track name column. */
const NAMES = 180;
const RULER_HEIGHT = 24;
/** Logical pixels from a key within which a press takes it. */
const KEY_HIT = 6;
/** Logical pixels a press moves before it drags. */
const DRAG = 4;
const SHIFT = 1;
const CTRL = 2;

export interface TimelineOptions {
  /** The edited App, whose clip files it edits. */
  readonly main: AppSession;
  /** The Play App, whose Animation Player the playhead follows while playing. */
  readonly game: AppSession;
  readonly selection: () => Selection;
  /** Whether the edited App's Game is playing, when there is no pose preview. */
  readonly playing: () => boolean;
  readonly surface: () => Optional<{
    readonly tree: UiTree;
    readonly controller: UiInteractionController;
  }>;
  readonly rebuild: () => void;
  readonly requestFrame: () => void;
}

/** The Timeline Panel, as the Editor App wires it in. */
export interface Timeline {
  build(ctx: BuildContext): UiNode;
  /** Once a frame: follows the Selection, plays the preview by `dt` seconds and resends its pose. */
  frame(dt: number): void;
  /** The edited App wrote these Components, or nothing for a fresh read of all of it. */
  changed(components: Optional<ReadonlySet<string>>): void;
  register(commands: CommandRegistry): void;
}

/** What the Active Entity animates with: the Animation Player above it and its clips. */
type Target =
  | { readonly kind: "none" }
  | { readonly kind: "no-player"; readonly entity: string }
  | {
      readonly kind: "player";
      readonly player: EntityRef;
      /** The Scene Instance at or above the Active Entity, which the preview poses. */
      readonly instance: Optional<EntityRef>;
      readonly slots: readonly string[];
      /** The Player's clips, then, once read, the other clips of the model file. */
      readonly clips: readonly string[];
      /** The file of the Scene Instance's Scene, such as a model. */
      readonly file: Optional<string>;
    };

type Gesture =
  | { readonly kind: "scrub" }
  | {
      readonly kind: "keys";
      readonly from: ClipData;
      readonly keys: readonly KeyRef[];
      readonly x: number;
      /** Its Undo Group, once the keys move. */
      group: Optional<UndoGesture>;
    }
  | {
      readonly kind: "box";
      readonly x: number;
      readonly y: number;
      readonly base: readonly KeyRef[];
      to: readonly [number, number];
    };

const clipArgs = schema.object({ clip: schema.string() });

/** The Asset Path of a clip reference. */
const pathOf = (ref: string) => ref.slice(KIND.length);
/** Whether the clip is a `.ianim` file the Timeline can write. */
const authored = (ref: string) => !ref.includes("#") && ref.endsWith(".ianim");
/** A clip's short name: its `#` name's last part, or its file's name. */
const clipName = (ref: string) => {
  const path = pathOf(ref);
  const hash = path.indexOf("#");
  return (hash < 0 ? path : path.slice(hash + 1)).split("/").at(-1) ?? path;
};

/** The clip as a `.ianim` file holds it. */
const fileJson = ({ duration, targetPaths, channels }: ClipData): JsonObject => ({
  duration,
  ...(targetPaths && { targetPaths: { ...targetPaths } }),
  channels: channels.map(({ target, path, interpolation, times, values }) => ({
    target,
    path,
    interpolation,
    times: [...times],
    values: [...values],
  })),
});

/** JSON with every object's keys sorted, so two documents compare whatever their key order. */
const canonical = (v: unknown): unknown =>
  Array.isArray(v)
    ? v.map(canonical)
    : v !== null && typeof v === "object"
      ? Object.fromEntries(
          Object.keys(v)
            .sort()
            .map((k) => [k, canonical((v as Record<string, unknown>)[k])]),
        )
      : v;
const sameJson = (a: unknown, b: unknown) =>
  JSON.stringify(canonical(a)) === JSON.stringify(canonical(b));

const isKind = (e: unknown, kind: string) => e instanceof IcicleError && e.kind === kind;

/**
 * The Timeline Panel: the Animation Clip of the Active Entity's Animation Player as a track per
 * Channel, a playhead that poses its Scene Instance with `animation.preview`, playback, zoom and
 * pan, and key edits written to the clip's `.ianim` file as Undo Groups.
 */
export function createTimeline(options: TimelineOptions): Timeline {
  const { surface, rebuild, requestFrame, main } = options;
  const { call, undo } = main;
  let registry: Optional<CommandRegistry>;
  let target: Target = { kind: "none" };
  /** What the Selection and the Undo Stack were when the target was last read. */
  let followed = "";
  let resolving = 0;
  let clip: Optional<string>;
  let data: Optional<ClipData>;
  let clipState: "loading" | "failed" | "ready" = "loading";
  let retryIn = 0;
  let time = 0;
  let playing = false;
  let loop = true;
  let view: Optional<TimeView>;
  let selected: readonly KeyRef[] = [];
  const rows = new Set<number>();
  let gesture: Optional<Gesture>;
  /** The pose preview: whether one is shown, whether to send it again, and whether a send is on its way. */
  let posed = false;
  let poseDue = false;
  let posing = false;
  /** Sends of the pose left to retry while the Scene Instance is not ready. */
  let retries = 0;
  /** Clip data to give the clip with `asset.preview`, and whether a send is on its way. */
  let previewDue: Optional<ClipData>;
  let previewing = false;
  /** Whether the clip waits for a reload to take effect before it is posed again. */
  let reloading = false;
  let checking = false;
  /** Whether a read of the Play App's Animation Player is on its way. */
  let following = false;

  const run = (id: string, args?: JsonValue) =>
    void registry?.run(id, args, "button", true).then(() => rebuild());
  const editable = () => clip !== undefined && authored(clip) && data !== undefined;
  const duration = () => data?.duration ?? 0;
  const instance = () => (target.kind === "player" ? target.instance : undefined);

  // ---- The target and its clip ----

  async function readTarget(active: string): Promise<Target> {
    let entity: EntityRef = active;
    let player: Optional<EntityRef>;
    let found: Optional<EntityRef>;
    let slots: string[] = [];
    let scene: Optional<string>;
    for (let depth = 0; depth < 64; depth++) {
      let read: { entity: number; sceneId?: Optional<string>; components: JsonObject };
      try {
        read = (await call("world.get_components", {
          entity,
          components: [PLAYER, INSTANCE, "icicle.ChildOf"],
        })) as typeof read;
      } catch {
        break;
      }
      const ref = read.sceneId ?? read.entity;
      const p = read.components[PLAYER] as Optional<{ clip: (string | null)[] }>;
      if (player === undefined && p) {
        player = ref;
        slots = p.clip.filter((c): c is string => typeof c === "string" && c !== "");
      }
      const i = read.components[INSTANCE] as Optional<{ scene: string }>;
      if (found === undefined && i) {
        found = ref;
        scene = i.scene;
      }
      const parent = (read.components["icicle.ChildOf"] as Optional<{ parent: number }>)?.parent;
      if (parent === undefined || (player !== undefined && found !== undefined)) break;
      entity = parent;
    }
    if (player === undefined) return { kind: "no-player", entity: active };
    const file = scene?.slice(scene.indexOf(":") + 1).split("#", 1)[0] || undefined;
    return { kind: "player", player, instance: found, slots, clips: slots, file };
  }

  /** The clips the file imports to, which an import of it afresh lists. */
  async function clipsOf(file: string): Promise<string[]> {
    const listed = (await call("asset.file", { path: file }).catch(() => undefined)) as Optional<{
      assets: { path: string; kind: string }[];
    }>;
    return (listed?.assets ?? []).flatMap((a) =>
      a.kind === KIND.slice(0, -1) ? [`${KIND}${a.path}`] : [],
    );
  }

  /** Reads the target again, keeping the clip shown when the target still has it. */
  async function follow(active: Optional<string>) {
    const token = ++resolving;
    const next: Target = active === undefined ? { kind: "none" } : await readTarget(active);
    if (token !== resolving) return;
    const before = instance();
    target = next;
    const file = next.kind === "player" ? next.file : undefined;
    const clips = next.kind === "player" ? next.clips : [];
    const ofFile = (ref: string) => file !== undefined && pathOf(ref).startsWith(`${file}#`);
    const keep =
      clip !== undefined && (clips.includes(clip) || ofFile(clip)) && instance() === before;
    if (!keep) {
      if (posed) void endPreview();
      show(clips[0]);
    }
    rebuild();
    // Importing a model afresh can take a while, so its other clips join the list when read.
    if (file === undefined) return;
    const more = await clipsOf(file);
    if (token !== resolving || target.kind !== "player") return;
    target = { ...target, clips: [...new Set([...target.clips, ...more])] };
    if (clip === undefined) show(target.clips[0]);
    rebuild();
  }

  function show(ref: Optional<string>) {
    if (ref === clip) return;
    cancelTracks();
    clip = ref;
    data = undefined;
    view = undefined;
    selected = [];
    rows.clear();
    playing = false;
    time = 0;
    clipState = "loading";
    poseDue = false;
    if (ref !== undefined) void load(ref);
  }

  async function load(ref: string) {
    try {
      const read = (await call("animation.clip_channels", { clip: ref })) as ClipData;
      if (clip !== ref) return;
      data = { duration: read.duration, targetPaths: read.targetPaths, channels: read.channels };
      clipState = "ready";
    } catch (e) {
      if (clip !== ref) return;
      // A clip still loading is read again a few frames on.
      if (isKind(e, "icicle.bad_state") && (e as IcicleError).details) {
        const { state } = (e as IcicleError).details as { state?: string };
        if (state === "loading") {
          retryIn = 6;
          requestFrame();
          return;
        }
      }
      clipState = "failed";
    }
    rebuild();
  }

  // ---- The pose preview ----

  async function endPreview() {
    posed = false;
    playing = false;
    await call("animation.clear_preview", {}).catch(() => {});
  }

  function pose() {
    poseDue = true;
    retries = 120;
    requestFrame();
  }

  function sendPose() {
    const entity = instance();
    if (!poseDue || posing || reloading || !clip || entity === undefined || options.playing())
      return;
    poseDue = false;
    posing = true;
    void call("animation.preview", { entity, clip, time })
      .then(() => {
        posed = true;
      })
      .catch((e) => {
        // A Scene Instance still spawning is posed again once it has, for about two seconds.
        if (isKind(e, "icicle.bad_state") && retries-- > 0) poseDue = true;
      })
      .finally(() => {
        posing = false;
        requestFrame();
      });
  }

  function sendClipPreview() {
    const next = previewDue;
    if (!next || previewing || !clip) return;
    previewDue = undefined;
    previewing = true;
    void call("asset.preview", { ref: clip, json: fileJson(next) })
      .then(() => {
        reloading = true;
        pose();
      })
      .catch(() => {})
      .finally(() => {
        previewing = false;
        requestFrame();
      });
  }

  /** Once the clip's reload took effect, poses it again. */
  function checkReload() {
    if (!reloading || checking || !clip) return;
    checking = true;
    void call("asset.info", { ref: clip })
      .then((info) => {
        if (!(info as { pending: boolean }).pending) reloading = false;
      })
      .catch(() => {
        reloading = false;
      })
      .finally(() => {
        checking = false;
        requestFrame();
      });
  }

  /** While playing, the playhead shows where the Play App's Animation Player is in the clip. */
  function followPlay() {
    if (following || target.kind !== "player" || !clip) return;
    const ref = clip;
    following = true;
    void options.game
      .call("world.get_components", { entity: target.player, components: [PLAYER] })
      .then(
        (read) => {
          const p = (read as { components: JsonObject }).components[PLAYER] as Optional<{
            clip: (string | null)[];
            time: number[];
          }>;
          const slot = p?.clip.indexOf(ref) ?? -1;
          const at = slot < 0 ? undefined : p?.time[slot];
          if (at === undefined || ref !== clip || at === time) return;
          time = at;
          rebuild();
        },
        () => {},
      )
      .finally(() => {
        following = false;
      });
  }

  function seek(to: number) {
    // The playhead follows the Play App while playing.
    if (options.playing()) return;
    time = Math.min(Math.max(0, to), duration());
    pose();
    rebuild();
  }

  // ---- Edits ----

  /** Writes `after` over `expected` in the clip's file, unless another client changed it since. */
  async function rewrite(ref: string, expected: ClipData, after: ClipData, force: boolean) {
    const path = pathOf(ref);
    if (!force) {
      const { json } = (await call("asset.read", { path })) as { json: JsonValue };
      if (!sameJson(json, fileJson(expected)))
        throw new IcicleError("icicle.conflict", `"${path}" changed since this edit.`);
    }
    await call("asset.write", { path, json: fileJson(after) });
    if (clip === ref) {
      data = after;
      selected = [];
      reloading = true;
      pose();
      rebuild();
    }
  }

  /** Writes `after` to the clip's file as one undoable write, inside `group` or the open one. */
  async function commit(
    before: ClipData,
    after: ClipData,
    group: Pick<UndoGesture, "record"> = undo,
  ) {
    const ref = clip;
    if (!ref) return;
    data = after;
    await call("asset.write", { path: pathOf(ref), json: fileJson(after) });
    group.record({
      undo: (force) => rewrite(ref, after, before, force),
      redo: (force) => rewrite(ref, before, after, force),
    });
    reloading = true;
    pose();
    rebuild();
  }

  // ---- Pointer gestures ----

  const laneOrigin = (): Optional<{ x: number; width: number }> => {
    const ruler = surface()?.tree.findKey(RULER);
    return ruler && { x: ruler.x, width: ruler.width };
  };

  /** The track row and lane x of a window point over the tracks. */
  function trackAt(x: number, y: number): Optional<{ row: number; lx: number }> {
    const s = surface();
    const list = s?.tree.findKey(TRACKS);
    const lane = laneOrigin();
    if (!s || !list || !lane || !data) return undefined;
    const rowHeight = list.node.virtual?.rowHeight ?? 24;
    const scroll = s.tree.scrollPosition(list.id)[1] ?? 0;
    const row = Math.floor((y - list.y + scroll) / rowHeight);
    if (row < 0 || row >= data.channels.length) return undefined;
    return { row, lx: x - lane.x };
  }

  function keyAt(row: number, lx: number): Optional<KeyRef> {
    const times = data?.channels[row]?.times ?? [];
    if (!view) return undefined;
    let best: Optional<KeyRef>;
    let gap = KEY_HIT;
    times.forEach((t, index) => {
      const d = Math.abs(timeToX(view as TimeView, t) - lx);
      if (d <= gap) {
        gap = d;
        best = { channel: row, index };
      }
    });
    return best;
  }

  const same = (a: KeyRef, b: KeyRef) => a.channel === b.channel && a.index === b.index;
  const isSelected = (k: KeyRef) => selected.some((s) => same(s, k));

  /** The keys inside the window rectangle from `a` to `b`. */
  function keysIn(a: readonly [number, number], b: readonly [number, number]): KeyRef[] {
    const s = surface();
    const list = s?.tree.findKey(TRACKS);
    const lane = laneOrigin();
    if (!s || !list || !lane || !data || !view) return [];
    const rowHeight = list.node.virtual?.rowHeight ?? 24;
    const scroll = s.tree.scrollPosition(list.id)[1] ?? 0;
    const [x0, x1] = [Math.min(a[0], b[0]), Math.max(a[0], b[0])];
    const [y0, y1] = [Math.min(a[1], b[1]), Math.max(a[1], b[1])];
    const inside: KeyRef[] = [];
    data.channels.forEach((c, channel) => {
      const y = list.y + channel * rowHeight + rowHeight / 2 - scroll;
      if (y < y0 - KEY_HIT || y > y1 + KEY_HIT) return;
      c.times.forEach((t, index) => {
        const x = lane.x + timeToX(view as TimeView, t);
        if (x >= x0 - KEY_HIT && x <= x1 + KEY_HIT) inside.push({ channel, index });
      });
    });
    return inside;
  }

  function pressTracks(e: UiPointerEvent) {
    if (e.button !== 0) return;
    const hit = trackAt(e.x, e.y);
    if (!hit || !data) {
      gesture = undefined;
      return;
    }
    if (hit.lx < 0) {
      // The name column picks tracks.
      if (e.modifiers & CTRL) {
        if (!rows.delete(hit.row)) rows.add(hit.row);
      } else {
        rows.clear();
        rows.add(hit.row);
      }
      rebuild();
      return;
    }
    const key = keyAt(hit.row, hit.lx);
    const additive = (e.modifiers & (CTRL | SHIFT)) !== 0;
    if (!key) {
      if (!additive) selected = [];
      gesture = { kind: "box", x: e.x, y: e.y, base: selected, to: [e.x, e.y] };
      rebuild();
      return;
    }
    if (e.modifiers & CTRL && isSelected(key)) {
      selected = selected.filter((k) => !same(k, key));
      rebuild();
      return;
    }
    if (!isSelected(key)) selected = additive ? [...selected, key] : [key];
    if (editable()) {
      gesture = { kind: "keys", from: data, keys: selected, x: e.x, group: undefined };
    }
    rebuild();
  }

  function dragTracks(e: UiDragEvent) {
    const g = gesture;
    if (!g || !view) return;
    if (g.kind === "box") {
      g.to = [e.x, e.y];
      const inside = keysIn([g.x, g.y], g.to);
      selected = [...g.base, ...inside.filter((k) => !g.base.some((b) => same(b, k)))];
      rebuild();
      return;
    }
    if (g.kind !== "keys") return;
    if (!g.group && Math.abs(e.x - g.x) <= DRAG) return;
    g.group ??= undo.begin((m) => m.timeline.moveKeys, { stop: () => stopTracks(g) });
    const moved = moveKeys(g.from, g.keys, (e.x - g.x) / view.scale);
    if (data && sameJson(fileJson(moved.clip), fileJson(data))) return;
    data = moved.clip;
    selected = moved.keys;
    previewDue = moved.clip;
    requestFrame();
    rebuild();
  }

  async function releaseTracks() {
    const g = gesture;
    gesture = undefined;
    if (g?.kind === "box") rebuild();
    if (g?.kind !== "keys" || !g.group) return;
    const to = data;
    const written = undo.group(
      (m) => m.timeline.moveKeys,
      async (group) => {
        try {
          if (to) await commit(g.from, to, group);
        } catch {
          // The file kept the keys where they were.
          data = g.from;
          rebuild();
        }
      },
    );
    g.group.end();
    await written;
  }

  /** Puts the keys a drag moved back where they were. */
  function stopTracks(g: Extract<Gesture, { kind: "keys" }>) {
    gesture = undefined;
    data = g.from;
    selected = g.keys;
    previewDue = undefined;
    // The file never changed; reading it again ends the preview of the moved keys.
    if (clip !== undefined)
      void call("asset.reload", { ref: clip })
        .catch(() => {})
        .then(() => {
          reloading = true;
          pose();
        });
    rebuild();
  }

  function cancelTracks() {
    const g = gesture;
    gesture = undefined;
    if (g?.kind === "keys") void g.group?.cancel();
    rebuild();
  }

  function scrub(x: number) {
    const lane = laneOrigin();
    if (!lane || !view) return;
    playing = false;
    seek(snap(xToTime(view, x - lane.x)));
  }

  function wheel(e: UiWheelEvent) {
    const lane = laneOrigin();
    if (!lane || !view) return;
    const ticks = e.dy !== 0 ? e.dy : e.dx;
    if (e.modifiers & CTRL) {
      e.stop();
      view = zoomAt(view, e.x - lane.x, 1.25 ** Math.sign(ticks));
      rebuild();
    } else if (e.modifiers & SHIFT) {
      e.stop();
      view = { ...view, start: view.start - (Math.sign(ticks) * 60) / view.scale };
      rebuild();
    }
  }

  // ---- The UI ----

  const font = (ctx: BuildContext, token: "body" | "caption") => ({
    family: "ui",
    size: ctx.t.type[token].fontSize,
    lineHeight: ctx.t.type[token].lineHeight,
  });

  /** An icon button of the toolbar that runs `command`; `on` draws it as a toggle that is on. */
  function iconButton(ctx: BuildContext, command: string, glyph: IconName, on = false): UiNode {
    const { t } = ctx;
    const tooltip = ctx.commandTooltip(command);
    const disabled = tooltip.reason !== undefined;
    return {
      key: command,
      role: "button",
      name: tooltip.title,
      states: { disabled, checked: on },
      tooltip,
      style: {
        width: t.size.control,
        height: t.size.control,
        flexShrink: 0,
        radius: t.radius.sm,
        alignItems: "center",
        justifyContent: "center",
        background: on ? t.color.state.press : undefined,
        color: disabled ? t.color.text.disabled : on ? t.color.accent.base : t.color.text.secondary,
      },
      variants: disabled
        ? {}
        : {
            hover: {
              background: on
                ? composite(t.color.state.hover, t.color.state.press)
                : t.color.state.hover,
              color: on ? t.color.accent.base : t.color.text.primary,
            },
            press: { background: t.color.state.press },
          },
      children: [{ ...icon(glyph, t.size.icon), key: "icon" }],
      onClick: () => run(command),
    };
  }

  /** A button with a command's title as its text. */
  function textButton(ctx: BuildContext, command: string): UiNode {
    const { t } = ctx;
    const tooltip = ctx.commandTooltip(command);
    const disabled = tooltip.reason !== undefined;
    return {
      key: command,
      role: "button",
      name: tooltip.title,
      states: { disabled },
      tooltip,
      style: {
        height: t.size.control,
        flexShrink: 0,
        padding: [0, 8],
        radius: t.radius.sm,
        alignItems: "center",
        justifyContent: "center",
        background: t.color.surface.raised,
        color: disabled ? t.color.text.disabled : t.color.text.primary,
      },
      variants: disabled
        ? {}
        : { hover: { background: composite(t.color.state.hover, t.color.surface.raised) } },
      text: { content: tooltip.title, style: font(ctx, "body") },
      onClick: () => run(command),
    };
  }

  function toolbar(ctx: BuildContext): UiNode {
    const { t, msg, fmt } = ctx;
    const frame = Math.round(time * FPS);
    const readout = { ...font(ctx, "body"), features: ["tnum"] };
    return {
      key: "timeline-toolbar",
      role: "toolbar",
      name: msg.panels.timeline,
      style: {
        height: t.size.toolbar,
        flexShrink: 0,
        flexDirection: "row",
        alignItems: "center",
        gap: 4,
        padding: [0, 8],
      },
      children: [
        iconButton(ctx, "timeline.first-frame", "skip-back"),
        iconButton(ctx, "timeline.toggle-playback", playing ? "pause" : "play", playing),
        iconButton(ctx, "timeline.last-frame", "skip-forward"),
        iconButton(ctx, "timeline.toggle-loop", "loop", loop),
        {
          key: "readout",
          style: { flexDirection: "row", alignItems: "center", gap: 8, padding: [0, 8] },
          children: [
            {
              key: "frame",
              style: { minWidth: 32, color: t.color.text.primary },
              text: verbatim({ content: fmt.integer(frame), style: readout }),
            },
            {
              key: "seconds",
              style: { color: t.color.text.tertiary },
              text: verbatim({ content: fmt.quantity(time, "s", 2), style: readout }),
            },
          ],
        },
        { key: "spacer", style: { flexGrow: 1 } },
        ...(clip !== undefined && !authored(clip)
          ? [textButton(ctx, "timeline.make-editable")]
          : []),
        iconButton(ctx, "timeline.add-key", "add-keyframe"),
        {
          key: "clip-picker",
          role: "button",
          name: clip === undefined ? msg.timeline.clip : clipName(clip),
          tooltip: ctx.commandTooltip("timeline.pick-clip"),
          style: {
            height: t.size.control,
            maxWidth: 220,
            flexShrink: 1,
            minWidth: 0,
            flexDirection: "row",
            alignItems: "center",
            gap: 4,
            padding: [0, 6, 0, 8],
            radius: t.radius.sm,
            background: t.color.surface.control,
            color: t.color.text.primary,
          },
          variants: {
            hover: { background: composite(t.color.state.hover, t.color.surface.control) },
          },
          children: [
            {
              key: "name",
              style: { flexShrink: 1, minWidth: 0 },
              text: verbatim({
                content: clip === undefined ? msg.timeline.clip : clipName(clip),
                style: font(ctx, "body"),
                maxLines: 1,
              }),
            },
            {
              ...icon("chevron-down", t.size.iconSm),
              key: "chevron",
              style: { flexShrink: 0, color: t.color.text.tertiary },
            },
          ],
          onClick: () => run("timeline.pick-clip"),
        },
      ],
    };
  }

  function empty(ctx: BuildContext, message: string, hint?: string, command?: string): UiNode {
    const { t } = ctx;
    return {
      key: "timeline-empty",
      style: {
        flexGrow: 1,
        alignItems: "center",
        justifyContent: "center",
        gap: 8,
        padding: t.size.pad.panel,
      },
      children: [
        {
          key: "message",
          style: { color: t.color.text.secondary },
          text: { content: message, style: font(ctx, "body") },
        },
        ...(hint === undefined
          ? []
          : [
              {
                key: "hint",
                style: { color: t.color.text.tertiary },
                text: { content: hint, style: font(ctx, "body") },
              },
            ]),
        ...(command === undefined ? [] : [textButton(ctx, command)]),
      ],
    };
  }

  function ruler(ctx: BuildContext, width: number): UiNode {
    const { t, fmt, msg } = ctx;
    const v = view;
    const ticks = v ? rulerTicks(v, width) : [];
    const x = v ? timeToX(v, time) : 0;
    const label = { ...font(ctx, "caption"), features: ["tnum"] };
    return {
      key: RULER,
      role: "slider",
      name: msg.timeline.ruler,
      interactive: true,
      style: {
        position: "relative",
        flexGrow: 1,
        height: RULER_HEIGHT,
        overflow: "clip",
        cursor: "ew-resize",
      },
      onPointerDown(e) {
        if (e.button !== 0) return;
        gesture = { kind: "scrub" };
        scrub(e.x);
      },
      onDrag: (e) => gesture?.kind === "scrub" && scrub(e.x),
      onPointerUp() {
        gesture = undefined;
      },
      children: [
        ...ticks.flatMap(({ frame, major }) => {
          const tx = Math.round(timeToX(v as TimeView, frame / FPS));
          const line: UiNode = {
            key: `tick-${frame}`,
            pointerEvents: "none",
            style: {
              position: "absolute",
              left: tx,
              bottom: 0,
              width: t.stroke.hairline,
              height: major ? 8 : 4,
              background: major ? t.color.border.strong : t.color.border.default,
            },
          };
          if (!major) return [line];
          const text: UiNode = {
            key: `label-${frame}`,
            pointerEvents: "none",
            style: { position: "absolute", left: tx + 4, top: 2, color: t.color.text.tertiary },
            text: verbatim({ content: fmt.integer(frame), style: label }),
          };
          return [line, text];
        }),
        {
          key: "playhead",
          pointerEvents: "none",
          style: {
            position: "absolute",
            left: Math.round(x) - 4,
            top: 2,
            width: 9,
            height: 12,
            radius: t.radius.sm,
            background: t.color.accent.base,
          },
        },
      ],
    };
  }

  function track(ctx: BuildContext, channel: number, width: number, focused: boolean): UiNode {
    const { t, msg } = ctx;
    const c = data?.channels[channel];
    if (!c || !data) return { key: `track-${channel}` };
    const name = data.targetPaths?.[String(c.target)]?.split("/").at(-1) ?? `#${c.target}`;
    const picked = rows.has(channel);
    const selection = focused ? t.color.selection.focused : t.color.selection.unfocused;
    const v = view;
    const keys: UiNode[] = v
      ? c.times.flatMap((time, index) => {
          const x = timeToX(v, time);
          if (x < -KEY_HIT || x > width + KEY_HIT) return [];
          const on = isSelected({ channel, index });
          return [
            {
              ...icon("keyframe", t.size.iconXs),
              key: `key-${index}`,
              pointerEvents: "none",
              style: {
                position: "absolute",
                left: Math.round(x) - t.size.iconXs / 2,
                top: (t.size.row - t.size.iconXs) / 2,
                color: on
                  ? t.color.accent.base
                  : editable()
                    ? t.color.text.secondary
                    : t.color.text.tertiary,
              },
            } satisfies UiNode,
          ];
        })
      : [];
    return {
      key: `track-${channel}`,
      role: "listitem",
      name: msg.timeline.track({ target: name, path: c.path }),
      states: { selected: picked },
      style: { flexDirection: "row", alignItems: "center" },
      children: [
        {
          key: "name",
          style: {
            width: NAMES,
            height: "100%",
            flexShrink: 0,
            flexDirection: "row",
            alignItems: "center",
            gap: 6,
            padding: [0, 8, 0, 12],
            margin: [0, 4],
            radius: t.radius.sm,
            background: picked ? selection : undefined,
            color: picked ? t.color.text.primary : t.color.text.secondary,
          },
          children: [
            {
              key: "target",
              style: { flexShrink: 1, minWidth: 0 },
              text: verbatim({ content: name, style: font(ctx, "body"), maxLines: 1 }),
            },
            {
              key: "path",
              style: { flexShrink: 0, color: t.color.text.tertiary },
              text: verbatim({ content: c.path, style: font(ctx, "caption") }),
            },
          ],
        },
        {
          key: "lane",
          style: { position: "relative", flexGrow: 1, height: "100%", overflow: "clip" },
          children: keys,
        },
      ],
    };
  }

  function tracks(ctx: BuildContext): UiNode {
    const { t, msg } = ctx;
    const s = surface();
    const focused = s !== undefined && s.controller.focusedPanel(s.tree) === "timeline";
    const lane = laneOrigin();
    const width = lane?.width ?? 0;
    const count = data?.channels.length ?? 0;
    const lanes = s?.tree.findKey(BODY);
    const v = view;
    const playhead =
      v && lanes && lane
        ? [
            {
              key: "playhead-line",
              pointerEvents: "none" as const,
              style: {
                position: "absolute" as const,
                left: lane.x - lanes.x + Math.round(timeToX(v, time)),
                top: 0,
                width: t.stroke.hairline,
                height: "100%" as const,
                background: t.color.accent.base,
              },
            },
          ]
        : [];
    const box =
      gesture?.kind === "box" && lanes
        ? [
            {
              key: "box",
              pointerEvents: "none" as const,
              style: {
                position: "absolute" as const,
                left: Math.min(gesture.x, gesture.to[0]) - lanes.x,
                top: Math.min(gesture.y, gesture.to[1]) - lanes.y,
                width: Math.abs(gesture.to[0] - gesture.x),
                height: Math.abs(gesture.to[1] - gesture.y),
                background: t.color.accent.muted,
                border: { width: t.stroke.hairline, color: t.color.accent.base },
              },
            },
          ]
        : [];
    return {
      key: BODY,
      style: { position: "relative", flexGrow: 1, minHeight: 0, flexDirection: "column" },
      onWheel: wheel,
      children: [
        {
          key: "header",
          style: {
            height: RULER_HEIGHT,
            flexShrink: 0,
            flexDirection: "row",
            border: { width: [0, 0, t.stroke.hairline, 0], color: t.color.border.subtle },
          },
          children: [{ key: "corner", style: { width: NAMES, flexShrink: 0 } }, ruler(ctx, width)],
        },
        {
          ...virtualList({
            key: TRACKS,
            count,
            rowHeight: t.size.row,
            row: (i) => track(ctx, i, width, focused),
            style: { flexGrow: 1, flexBasis: 0, minHeight: 0 },
          }),
          name: msg.timeline.tracks,
          focusable: true,
          defaultFocus: true,
          interactive: true,
          onPointerDown: pressTracks,
          onDrag: dragTracks,
          onPointerUp: () => void releaseTracks(),
          onPointerCancel: cancelTracks,
        },
        ...playhead,
        ...box,
      ],
    };
  }

  // ---- Commands ----

  /** What writes main's World waits for Stop: the Panels show the Play App's meanwhile. */
  const needsStop = () =>
    options.playing() ? (m: Messages) => m.commands.availableWhileNotPlaying : undefined;
  const needsClip = () =>
    data === undefined ? (m: Messages) => m.timeline.noClipShown : undefined;
  const needsEdit = () =>
    needsClip() ?? (editable() ? undefined : (m: Messages) => m.timeline.readOnly);
  /** Every key time of the shown tracks, ascending. */
  const keyTimes = () =>
    [...new Set(data?.channels.flatMap((c) => [...c.times]) ?? [])].sort((a, b) => a - b);

  function register(commands: CommandRegistry): void {
    registry = commands;
    const step = (id: string, title: (m: Messages) => string, to: () => number) =>
      commands.register({
        id,
        title,
        enabled: needsClip,
        run() {
          playing = false;
          seek(to());
        },
      });
    commands.register({
      id: "timeline.toggle-playback",
      title: (m) => m.commands.timelineTogglePlayback,
      icon: "play",
      enabled: () => needsClip() ?? needsStop(),
      checked: () => playing,
      run() {
        playing = !playing;
        if (playing && time >= duration() && !loop) time = 0;
        pose();
        rebuild();
      },
    });
    commands.register({
      id: "timeline.toggle-loop",
      title: (m) => m.commands.timelineToggleLoop,
      icon: "loop",
      checked: () => loop,
      run() {
        loop = !loop;
        rebuild();
      },
    });
    step(
      "timeline.previous-frame",
      (m) => m.commands.timelinePreviousFrame,
      () => snap(time - 1 / FPS),
    );
    step(
      "timeline.next-frame",
      (m) => m.commands.timelineNextFrame,
      () => snap(time + 1 / FPS),
    );
    step(
      "timeline.back-ten-frames",
      (m) => m.commands.timelineBackTenFrames,
      () => snap(time - 10 / FPS),
    );
    step(
      "timeline.forward-ten-frames",
      (m) => m.commands.timelineForwardTenFrames,
      () => snap(time + 10 / FPS),
    );
    step(
      "timeline.first-frame",
      (m) => m.commands.timelineFirstFrame,
      () => 0,
    );
    step("timeline.last-frame", (m) => m.commands.timelineLastFrame, duration);
    step(
      "timeline.previous-key",
      (m) => m.commands.timelinePreviousKey,
      () => keyTimes().findLast((k) => k < time - 1e-6) ?? time,
    );
    step(
      "timeline.next-key",
      (m) => m.commands.timelineNextKey,
      () => keyTimes().find((k) => k > time + 1e-6) ?? time,
    );
    commands.register({
      id: "timeline.frame-all",
      title: (m) => m.commands.timelineFrameAll,
      enabled: needsClip,
      run() {
        const lane = laneOrigin();
        if (lane) view = frameAll(duration(), lane.width);
        rebuild();
      },
    });
    commands.register({
      id: "timeline.add-key",
      title: (m) => m.commands.timelineAddKey,
      icon: "add-keyframe",
      enabled: needsEdit,
      async run() {
        const before = data;
        if (!before || !clip) return;
        const channels = rows.size > 0 ? [...rows] : before.channels.map((_, i) => i);
        const read = await call("animation.clip_channels", { clip, at: time });
        const values = channels.map((c) => read.channels[c]?.value ?? []);
        await commit(before, insertKeys(before, channels, snap(time), values));
      },
    });
    commands.register({
      id: "timeline.delete-keys",
      title: (m) => m.commands.timelineDeleteKeys,
      icon: "delete",
      enabled: () =>
        needsEdit() ?? (selected.length === 0 ? (m: Messages) => m.timeline.noKeys : undefined),
      async run() {
        const before = data;
        if (!before) return;
        const after = deleteKeys(before, selected);
        selected = [];
        await commit(before, after);
      },
    });
    commands.register({
      id: "timeline.pick-clip",
      title: (m) => m.commands.timelinePickClip,
      params: clipArgs,
      enabled: () =>
        target.kind === "player" && target.clips.length > 0
          ? undefined
          : (m: Messages) => m.timeline.noPlayerShown,
      ask: (ctx) =>
        ctx.quickPick({
          placeholder: (m) => m.commands.searchClips,
          ...(clip !== undefined && { activeId: clip }),
          items: (target.kind === "player" ? target.clips : []).map((ref) => ({
            id: ref,
            label: clipName(ref),
            keys: pathOf(ref),
            value: { clip: ref },
          })),
        }),
      run(_ctx, { clip: ref }: SchemaValue<typeof clipArgs>) {
        if (posed) void endPreview();
        show(ref);
        rebuild();
      },
    });
    commands.register({
      id: "timeline.make-editable",
      title: (m) => m.commands.timelineMakeEditable,
      enabled: () =>
        needsStop() ??
        needsClip() ??
        (clip !== undefined && authored(clip) ? (m: Messages) => m.timeline.readOnly : undefined),
      async run(ctx) {
        const ref = clip;
        if (!ref || !data || target.kind !== "player") return;
        const path = pathOf(ref);
        const hash = path.indexOf("#");
        const file = hash < 0 ? path : path.slice(0, hash);
        const stem = file.replace(/\.[^./]*$/, "");
        const base = hash < 0 ? stem : `${stem}-${clipName(ref)}`;
        let written: Optional<string>;
        for (let n = 1; written === undefined && n < 100; n++) {
          const to = `${base}${n === 1 ? "" : `-${n}`}.ianim`;
          try {
            await call("asset.write", { path: to, json: fileJson(data), create: true });
            written = to;
          } catch (e) {
            if (!isKind(e, "icicle.invalid_params")) throw e;
          }
        }
        if (written === undefined) throw new Error(`Every name like "${base}.ianim" is taken.`);
        const next = `${KIND}${written}`;
        const { player } = target;
        const read = (await call("world.get_components", {
          entity: player,
          components: [PLAYER],
        })) as { components: JsonObject };
        const slots = (read.components[PLAYER] as { clip: (string | null)[] }).clip;
        if (slots.includes(ref)) {
          await ctx.call(main.id, "world.mutate_components", {
            entity: player,
            components: { [PLAYER]: { clip: slots.map((c) => (c === ref ? next : c)) } },
          });
        }
        show(next);
        followed = "";
        return { path: written };
      },
    });
    commands.register({
      id: "timeline.add-player",
      title: (m) => m.commands.timelineAddPlayer,
      enabled: () =>
        needsStop() ??
        (target.kind === "no-player" ? undefined : (m: Messages) => m.timeline.hasPlayer),
      async run(ctx) {
        if (target.kind !== "no-player") return;
        await ctx.call(main.id, "world.insert_components", {
          entity: target.entity,
          components: { [PLAYER]: {} },
        });
        followed = "";
      },
    });
    commands.register({
      id: "timeline.assign-clip",
      title: (m) => m.commands.timelineAssignClip,
      params: clipArgs,
      enabled: () =>
        needsStop() ??
        (target.kind === "player" ? undefined : (m: Messages) => m.timeline.noPlayerShown),
      async ask(ctx: CommandContext) {
        const items = await projectClips();
        return ctx.quickPick({
          placeholder: (m) => m.commands.searchClips,
          items: items.map((ref) => ({
            id: ref,
            label: clipName(ref),
            keys: pathOf(ref),
            value: { clip: ref },
          })),
        });
      },
      async run(ctx, { clip: ref }: SchemaValue<typeof clipArgs>) {
        if (target.kind !== "player") return;
        const { player } = target;
        const read = (await call("world.get_components", {
          entity: player,
          components: [PLAYER],
        })) as { components: JsonObject };
        const p = read.components[PLAYER] as { clip: (string | null)[]; weight: number[] };
        const free = Math.max(
          0,
          p.clip.findIndex((c) => !c),
        );
        await ctx.call(main.id, "world.mutate_components", {
          entity: player,
          components: {
            [PLAYER]: {
              clip: p.clip.map((c, i) => (i === free ? ref : c)),
              weight: p.weight.map((w, i) => (i === free && w === 0 ? 1 : w)),
            },
          },
        });
        followed = "";
      },
    });
  }

  /** Every Animation Clip of the Project: `.ianim` files and the clips models import to. */
  async function projectClips(): Promise<string[]> {
    const { paths } = (await call("asset.list", {})) as { paths: string[] };
    const clips = paths.filter((p) => p.endsWith(".ianim")).map((p) => `${KIND}${p}`);
    for (const path of paths.filter((p) => /\.(glb|gltf)$/i.test(p))) {
      const file = (await call("asset.file", { path }).catch(() => undefined)) as Optional<{
        assets: { path: string; kind: string }[];
      }>;
      for (const a of file?.assets ?? [])
        if (a.kind === KIND.slice(0, -1)) clips.push(`${KIND}${a.path}`);
    }
    return clips;
  }

  // Another App shows no pose, and has loaded or reloaded nothing yet.
  main.onReplaced(() => {
    reloading = false;
    if (!posed) return;
    posed = false;
    pose();
  });

  return {
    build(ctx: BuildContext): UiNode {
      const { msg } = ctx;
      const body: UiNode =
        target.kind === "none"
          ? empty(ctx, msg.timeline.noClip, msg.timeline.selectHint)
          : target.kind === "no-player"
            ? empty(ctx, msg.timeline.noPlayer, undefined, "timeline.add-player")
            : target.clips.length === 0
              ? empty(ctx, msg.timeline.noClips, undefined, "timeline.assign-clip")
              : clipState === "failed"
                ? empty(ctx, msg.timeline.failed)
                : !data
                  ? empty(ctx, msg.timeline.loading)
                  : tracks(ctx);
      return {
        key: "timeline",
        style: { position: "relative", flexGrow: 1, flexDirection: "column", minHeight: 0 },
        children: [...(target.kind === "player" && clip ? [toolbar(ctx)] : []), body],
      };
    },

    changed(components: Optional<ReadonlySet<string>>): void {
      if (!components || [PLAYER, INSTANCE, "icicle.ChildOf"].some((c) => components.has(c)))
        followed = "";
    },

    frame(dt: number): void {
      const active = options.selection().active ?? undefined;
      const key = `${active}|${undo.position}`;
      if (key !== followed) {
        followed = key;
        void follow(active);
      }
      if (retryIn > 0 && --retryIn === 0 && clip) void load(clip);
      // Play Mode ends the preview of the edited App.
      if (options.playing() && (posed || playing)) void endPreview().then(rebuild);
      if (options.playing()) followPlay();
      if (data && !view) {
        const lane = laneOrigin();
        if (lane && lane.width > 0) {
          view = frameAll(data.duration, lane.width);
          rebuild();
        }
      }
      if (playing && data) {
        let next = time + dt;
        if (next >= data.duration) {
          if (loop && data.duration > 0) next %= data.duration;
          else {
            next = data.duration;
            playing = false;
          }
        }
        time = next;
        pose();
        rebuild();
      }
      sendClipPreview();
      checkReload();
      sendPose();
    },

    register,
  };
}
