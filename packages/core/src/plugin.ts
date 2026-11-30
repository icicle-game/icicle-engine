import type { Optional } from "@icicle-engine/types";
import type { JsonObject } from "./component.ts";
import type { HostInput } from "./input.ts";
import {
  type Anchors,
  AppBuildError,
  type BuildIssue,
  type Identified,
  type IdRef,
  isOuter,
  type Kind,
  type RegisterItem,
  type Registry,
  reservedNamespaces,
  type Verb,
} from "./registry.ts";
import type { Schedule } from "./schedule.ts";
import type { System, SystemSet } from "./system.ts";
import type { TaskWorkerLifeline } from "./task-pool.ts";
import type { NativeUpscaler } from "./upscale.ts";
import type { World } from "./world.ts";

/**
 * Where the App presents one Window's frames: configure it with a GPU Session's device, then render
 * into `getCurrentTexture()` each frame, sized as its `canvas`.
 */
export type PresentationTarget = Pick<
  GPUCanvasContext,
  "configure" | "unconfigure" | "getCurrentTexture" | "canvas"
> & {
  /** Physical-to-logical pixel ratio (`devicePixelRatio` / OS DPI scale); defaults to 1. */
  readonly scaleFactor?: Optional<number>;
  /** Presents the acquired frame on native desktop surfaces; omitted by browser canvases. */
  present?(): void;
};

/** The Window Textures other Apps on the Shared Device render to, as an App's Host lends them. */
export interface WindowTextures {
  get(appId: string, window: string): Optional<GPUTexture>;
}

/** Resize edge or corner for interactive frameless window resizing. */
export type HostWindowResizeEdge = "n" | "s" | "e" | "w" | "ne" | "nw" | "se" | "sw";

/** Optional native desktop window controls for integrated frameless titlebars; omitted on Web. */
export interface HostWindowControls {
  minimize(window: string): void;
  toggleMaximize(window: string): void;
  isMaximized(window: string): boolean;
  close(window: string): void;
  /** Initiates an interactive OS window move (titlebar drag). */
  startMove(window: string): void;
  /** Initiates an interactive OS window edge/corner resize. */
  startResize(window: string, edge: HostWindowResizeEdge): void;
}

/** What the Host running the App can do; engine code checks these instead of probing globals. */
export interface Host {
  /** Which Host this is, such as `browser` or `node`; `app.info` reports it. */
  readonly name?: string;
  /** Whether memory can be shared between threads. */
  readonly sharedMemory: boolean;
  /** Whether the Host can start threads. */
  readonly threads: boolean;
  /** Whether the App Thread may block waiting. */
  readonly canBlock: boolean;
  /** How many cores the App may use. */
  readonly coreBudget: number;
  /** Milliseconds from an arbitrary start; with it the App times each Schedule and System. */
  now?(): number;
  /** Epoch milliseconds at zero on the Host clock, for aligning Task Pool Worker clocks. */
  readonly timeOrigin?: number;
  /** The WebGPU entry point GPU Sessions are created from, in a Plugin's `start`; absent without a GPU. */
  readonly gpu?: GPU;
  /** The native graphics API under `gpu`, such as `vulkan`, `metal` or `d3d12`; absent when unknown. */
  readonly gpuBackend?: Optional<string>;
  /**
   * The Shared Device the Host lends every App's GPU Session instead of `gpu`; the App never
   * destroys it. After it is lost the Host lends a new one, which each App borrows as it rebuilds.
   */
  readonly gpuDevice?: () => Promise<GPUDevice>;
  /**
   * Window Textures of the Apps on the same Shared Device, by appId and Window id: the texture the
   * Window last rendered to, premultiplied and display-encoded `rgba8unorm`, or undefined when it
   * has none. A UI image node samples one with `windowTexture`.
   */
  readonly windowTextures?: WindowTextures;
  /**
   * Where the App presents each Window's frames, by Window id, `main` the one the App started
   * with. The Host may add and delete entries while the App runs; render.add_window reads the
   * entry of the Window it adds. Absent, or without an entry, a Window renders to a texture of its
   * own. A target whose canvas is 0 wide takes the Window's size.
   */
  readonly presentationTargets?: ReadonlyMap<string, PresentationTarget>;
  /**
   * Host IO: encodes 8-bit RGBA pixels, row by row from the top, as a PNG file at `path`.
   * Absent when the Host cannot write files.
   */
  writeImage?(
    path: string,
    image: { readonly width: number; readonly height: number; readonly data: Uint8Array },
  ): Promise<void>;
  /**
   * Starts a Task Pool Worker whose thread serves `serveTaskWorker`; absent when the Host cannot.
   * When that thread ends without saying why (killed, out of memory), a thread that never blocks
   * calls `taskWorkerDied(lifeline, why)`, so the Step waiting for the Worker fails instead of
   * waiting forever.
   */
  spawnTaskWorker?(lifeline: TaskWorkerLifeline): TaskWorker;
  /** Host IO: files by path relative to the Project root, which they cannot leave. */
  readonly files?: HostFiles;
  /** Optional native upscaler backend (DLSS, FSR, XeSS, MetalFX); omitted on pure WebGPU Hosts. */
  readonly upscaler?: Optional<NativeUpscaler>;
  /** Optional Host Input and IME bridge for interactive 2D/3D GPU UI and gameplay. */
  readonly input?: Optional<HostInput>;
  /** Optional native desktop window controls for frameless integrated titlebars; omitted on Web. */
  readonly windowControls?: Optional<HostWindowControls>;
  /**
   * A system font that has a glyph for the code point, for text no Bundled Font covers; undefined
   * when there is none. Absent on Hosts whose output must not depend on the machine's fonts.
   */
  readonly fontFallback?: Optional<(codePoint: number) => Promise<Optional<HostFontFile>>>;
}

/** A font file the Host read for the Text Engine; `index` picks the font of a collection. */
export interface HostFontFile {
  readonly bytes: Uint8Array;
  readonly index: number;
  /** The font's family name, such as `Noto Sans CJK JP`. */
  readonly name: string;
  readonly path: string;
}

/** One end of a message channel between the App Thread and a Task Pool Worker. */
export interface TaskPort {
  postMessage(message: unknown): void;
  onMessage(listener: (message: unknown) => void): void;
}

/** A Task Pool Worker as the App Thread holds it; a Worker that fails to load reports it as a message. */
export interface TaskWorker extends TaskPort {
  terminate(): void;
}

/** Files under the Project root; every path is relative to it, with `/` between parts. */
export interface HostFiles {
  read(path: string): Promise<Uint8Array>;
  /** Creates the directories on the way. */
  write(path: string, bytes: Uint8Array): Promise<void>;
  /** Every file's path under the directory `dir` (`""` for the root), relative to `dir`. */
  list(dir: string): Promise<string[]>;
}

/** What a Plugin's `start` and `dispose` get: the frozen Registry, the World and the Host. */
export interface PluginContext {
  readonly registry: Registry;
  readonly world: World;
  readonly host: Host;
  /** Calls `listener` after every Step or Redraw that completes from now on. */
  onStep(listener: () => void): void;
}

/** Where a System goes: its Schedule is given separately, plus System Sets and anchors. */
export interface SystemPlacement extends Anchors {
  /** System Sets the Systems join. */
  readonly in?: Optional<readonly IdRef<SystemSet>[]>;
}

/** What a Plugin's `build` registers through; every call is recorded under that Plugin's name. */
export interface AppBuilder {
  add<T extends Identified, V extends Verb = Verb>(kind: Kind<T, V>, value: T): this;
  replace<T extends Identified, V extends Verb = Verb>(
    kind: Kind<T, V>,
    id: IdRef<T>,
    value: T,
  ): this;
  disable<T extends Identified, V extends Verb = Verb>(kind: Kind<T, V>, id: IdRef<T>): this;
  order<T extends Identified, V extends Verb = Verb>(
    kind: Kind<T, V>,
    id: IdRef<T>,
    anchors: Anchors,
  ): this;
  /** Adds Systems to a Schedule, each with the same System Sets and anchors. */
  addSystems(
    schedule: IdRef<Schedule>,
    systems: readonly System[],
    placement?: SystemPlacement,
  ): this;
  /** Expands declarative Registry Entries, Overrides and nested arrays in order. */
  register(...items: readonly RegisterItem[]): this;
  /** The values of `kind` every Plugin has added so far, in the order they were added. */
  added<T extends Identified, V extends Verb = Verb>(kind: Kind<T, V>): readonly T[];
}

export interface Plugin<C extends JsonObject = JsonObject> {
  /** `<namespace>.<segment>…`; the first segment is the Namespace it adds entries under. */
  readonly name: string;
  /** The full config; callers give any subset of its top-level keys. Must be JSON data. */
  readonly defaults?: C;
  readonly requires?: readonly PluginRef[];
  /** The id of the Backend contract it implements; one provider per contract in an App. */
  readonly provides?: string;
  /** Only registers; it has no World and no side effects, so it can run again anywhere. */
  build(app: AppBuilder, config: C): void;
  /**
   * Runs like `build`, once every Plugin has built, in Plugin order: it may register entries for
   * what other Plugins added, such as a System for each Component of some shape.
   */
  finish?(app: AppBuilder, config: C): void;
  /** Runs once on the App Thread after the Registry freezes, in Plugin order. */
  start?(ctx: PluginContext, config: C): void | Promise<void>;
  /** Runs in reverse Plugin order. */
  dispose?(ctx: PluginContext, config: C): void | Promise<void>;
}

/** Input to `definePlugin`: declarative `register` list/factory, optional imperative `build` escape hatch, or both. */
export interface PluginSpec<C extends JsonObject = Record<never, never>> {
  readonly name: string;
  readonly defaults?: C;
  readonly requires?: readonly PluginRef[];
  readonly provides?: string;
  /** Self-registering Registry Entries and Overrides, expanded before `build` when both are given. */
  readonly register?: Optional<readonly RegisterItem[] | ((config: C) => readonly RegisterItem[])>;
  build?(app: AppBuilder, config: C): void;
  finish?(app: AppBuilder, config: C): void;
  start?(ctx: PluginContext, config: C): void | Promise<void>;
  dispose?(ctx: PluginContext, config: C): void | Promise<void>;
}

// biome-ignore lint/suspicious/noExplicitAny: a Plugin of any config type.
export type AnyPlugin = Plugin<any>;

/**
 * A Plugin, a Plugin with config, an addressed Plugin, a Plugin Group, or the id of a Backend
 * contract someone must provide.
 */
export type PluginRef =
  | AnyPlugin
  | readonly [AnyPlugin, JsonObject]
  | AddressedPlugin
  | PluginGroup
  | string;

/** Where a Plugin is exported: a module every thread of the App can import, and the export's name. */
export interface PluginAddress {
  /** An absolute URL, or a specifier the importing threads resolve alike. */
  readonly module: string;
  /** `default` when omitted. */
  readonly export?: string;
  readonly config?: JsonObject;
}

/** A Plugin with its address, so Task Pool Workers can import it again and rebuild the App. */
export interface AddressedPlugin extends PluginAddress {
  readonly plugin: AnyPlugin;
}

/** Imports the Plugin at the address; give the result to `createApp` as a root Plugin. */
export async function importPlugin(address: PluginAddress): Promise<AddressedPlugin> {
  const name = address.export ?? "default";
  const module: Record<string, unknown> = await import(/* @vite-ignore */ address.module);
  const plugin = module[name];
  if (typeof (plugin as Optional<AnyPlugin>)?.build !== "function") {
    throw new Error(`Module "${address.module}" has no Plugin export "${name}".`);
  }
  return { ...address, plugin: plugin as AnyPlugin };
}

const noopBuild = (): void => {};

export function definePlugin<C extends JsonObject = Record<never, never>>(
  spec: PluginSpec<C>,
): Plugin<C> {
  const { register, build: customBuild, ...rest } = spec;
  const build: Plugin<C>["build"] =
    register === undefined
      ? (customBuild ?? noopBuild)
      : (app, config) => {
          const items = typeof register === "function" ? register(config) : register;
          app.register(...items);
          customBuild?.(app, config);
        };
  return { ...rest, build };
}

interface Member {
  readonly plugin: AnyPlugin;
  readonly config?: JsonObject;
}

/** An ordered set of Plugins added as a whole; it is not a Plugin. Each method returns a new group. */
export interface PluginGroup {
  readonly name: string;
  readonly members: readonly Member[];
  /** Names taken out with `without`; no remaining Plugin may require them. */
  readonly removed: readonly string[];
  readonly issues: readonly BuildIssue[];
  without(name: string): PluginGroup;
  configure(name: string, config: JsonObject): PluginGroup;
  replace(name: string, plugin: AnyPlugin): PluginGroup;
  add(plugin: AnyPlugin, at?: { readonly before?: string; readonly after?: string }): PluginGroup;
}

export function definePluginGroup(
  name: string,
  members: readonly (AnyPlugin | readonly [AnyPlugin, JsonObject])[],
): PluginGroup {
  const make = (
    members: readonly Member[],
    removed: readonly string[],
    issues: readonly BuildIssue[],
  ): PluginGroup => {
    /** Applies `change` to the member named `target`, or records that there is none. */
    const at = (target: string, change: (i: number) => PluginGroup): PluginGroup => {
      const i = members.findIndex((m) => m.plugin.name === target);
      if (i >= 0) return change(i);
      const issue: BuildIssue = {
        code: "plugin/unknown-member",
        kind: "plugin",
        id: target,
        plugins: [],
        message: `Plugin Group "${name}" has no member "${target}".`,
        hint: `Its members are ${members.map((m) => `"${m.plugin.name}"`).join(", ")}.`,
      };
      return make(members, removed, [...issues, issue]);
    };
    const splice = (i: number, n: number, ...items: Member[]) => members.toSpliced(i, n, ...items);
    return {
      name,
      members,
      removed,
      issues,
      without: (target) => at(target, (i) => make(splice(i, 1), [...removed, target], issues)),
      configure: (target, config) =>
        at(target, (i) => make(splice(i, 1, { ...members[i], config } as Member), removed, issues)),
      replace: (target, plugin) =>
        at(target, (i) => make(splice(i, 1, { ...members[i], plugin }), removed, issues)),
      add: (plugin, place = {}) => {
        const anchor = place.before ?? place.after;
        if (anchor === undefined) return make([...members, { plugin }], removed, issues);
        return at(anchor, (i) =>
          make(splice(place.before ? i : i + 1, 0, { plugin }), removed, issues),
        );
      },
    };
  };
  const list = members.map(
    (m): Member => (Array.isArray(m) ? { plugin: m[0], config: m[1] } : { plugin: m as AnyPlugin }),
  );
  return make(list, [], []);
}

export interface ResolvedPlugin {
  readonly plugin: AnyPlugin;
  /** Defaults merged with the winning config. */
  readonly config: JsonObject;
  /** Direct requirements: Plugin names and Backend contract ids. */
  readonly requires: readonly string[];
  /** "app" when the App lists it, else which Plugin's requires brought it in. */
  readonly addedBy: string;
}

export interface Resolution {
  /** Each Plugin after everything it requires; this is the registration order. */
  readonly plugins: readonly ResolvedPlugin[];
  /** Each Plugin's direct requirements, with contract ids replaced by their provider. */
  readonly graph: Readonly<Record<string, readonly string[]>>;
  /** Provider of each Backend contract. */
  readonly backends: Readonly<Record<string, string>>;
}

export interface ResolveOptions {
  readonly without?: readonly string[];
  readonly configure?: Readonly<Record<string, JsonObject>>;
}

/** A Namespace, optionally followed by more segments. */
const namePattern = /^[a-z][a-z0-9]*(\.[A-Za-z0-9_]+)*$/;

/** Who refers to a Plugin from the App options or the App's list. */
const APP = "";

/**
 * Orders Plugins depth first from the roots, each after what it requires, and settles each one's
 * config: the outermost referrer's config wins, and peers that disagree fail the build.
 */
export function resolvePlugins(
  roots: readonly PluginRef[],
  options: ResolveOptions = {},
): Resolution {
  const issues: BuildIssue[] = [];
  const issue = (code: string, id: string, plugins: string[], message: string, hint?: string) =>
    issues.push({ code, kind: "plugin", id, plugins, message, ...(hint && { hint }) });
  const byName = new Map<string, AnyPlugin>();
  const done = new Set<string>();
  const stack: string[] = [];
  const order: AnyPlugin[] = [];
  const refs = new Map<string, { referrer: string; config?: JsonObject }[]>();
  const direct = new Map<string, string[]>();
  const removed = new Set(options.without ?? []);
  /** Plugins named directly in some Plugin's requires, outside any group: [referrer, name]. */
  const hard: [string, string][] = [];
  const contracts: [string, string][] = [];
  const seen = new Set<string>();

  const visit = (ref: PluginRef, referrer: string): void => {
    if (typeof ref === "string") {
      direct.get(referrer)?.push(ref);
      contracts.push([referrer, ref]);
    } else if ("members" in ref) {
      issues.push(...ref.issues);
      for (const name of ref.removed) removed.add(name);
      for (const m of ref.members) visitPlugin(m.plugin, m.config, referrer, true);
    } else if (Array.isArray(ref)) {
      visitPlugin(ref[0], ref[1], referrer, false);
    } else if ("module" in ref) {
      visitPlugin(ref.plugin, ref.config, referrer, false);
    } else {
      visitPlugin(ref as AnyPlugin, undefined, referrer, false);
    }
  };
  const visitPlugin = (
    plugin: AnyPlugin,
    config: Optional<JsonObject>,
    referrer: string,
    inGroup: boolean,
  ): void => {
    const { name } = plugin;
    seen.add(name);
    const required = referrer !== APP && !inGroup;
    if (required) hard.push([referrer, name]);
    if (!required && removed.has(name)) return;
    direct.get(referrer)?.push(name);
    refs.set(name, [...(refs.get(name) ?? []), { referrer, ...(config && { config }) }]);
    const known = byName.get(name);
    if (known && known !== plugin) {
      issue(
        "plugin/duplicate-name",
        name,
        [name],
        `Two different Plugins are named "${name}".`,
        "Give each Plugin its own name.",
      );
      return;
    }
    if (done.has(name)) return;
    if (stack.includes(name)) {
      const loop = [...stack.slice(stack.indexOf(name)), name];
      issue(
        "plugin/cycle",
        name,
        loop.slice(0, -1),
        `Plugins require each other in a cycle: ${loop.map((n) => `"${n}"`).join(" -> ")}.`,
      );
      return;
    }
    byName.set(name, plugin);
    direct.set(name, []);
    stack.push(name);
    for (const r of plugin.requires ?? []) visit(r, name);
    stack.pop();
    done.add(name);
    order.push(plugin);
  };
  for (const root of roots) visit(root, APP);

  for (const [referrer, name] of hard) {
    if (!removed.has(name)) continue;
    issue(
      "plugin/removed-but-required",
      name,
      [referrer],
      `"${name}" was removed, but "${referrer}" requires it.`,
      `Keep "${name}", or remove "${referrer}" too.`,
    );
  }
  for (const name of [...(options.without ?? []), ...Object.keys(options.configure ?? {})]) {
    if (!seen.has(name))
      issue(
        "plugin/unknown",
        name,
        [],
        `The App options name Plugin "${name}", which is not in the App.`,
      );
  }

  const backends: Record<string, string> = {};
  for (const { name, provides } of order) {
    if (provides === undefined) continue;
    const other = backends[provides];
    if (other === undefined) backends[provides] = name;
    else
      issue(
        "plugin/duplicate-provider",
        provides,
        [other, name],
        `Both "${other}" and "${name}" provide "${provides}"; an App has one provider per contract.`,
        "Keep one of them.",
      );
  }
  for (const [referrer, contract] of contracts) {
    if (backends[contract] !== undefined) continue;
    const who = referrer === APP ? "The App" : `Plugin "${referrer}"`;
    issue(
      "plugin/missing-provider",
      contract,
      referrer === APP ? [] : [referrer],
      `${who} requires "${contract}", but no Plugin in this App provides it.`,
      `Add a Plugin that provides "${contract}".`,
    );
  }

  const graph: Record<string, string[]> = {};
  for (const [name, required] of direct) graph[name] = required.map((r) => backends[r] ?? r);
  const outer = (a: string, b: string): boolean =>
    a === APP ? b !== APP : b !== APP && isOuter(graph, a, b);

  const plugins = order.map((plugin): ResolvedPlugin => {
    const { name } = plugin;
    if (!namePattern.test(name)) {
      issue(
        "plugin/invalid-name",
        name,
        [name],
        `Plugin name "${name}" is not valid.`,
        `Names look like "<namespace>.<segment>…" with a lowercase namespace.`,
      );
    } else if (reservedNamespaces.includes(name.split(".", 1)[0] as string)) {
      issue(
        "plugin/reserved-namespace",
        name,
        [name],
        `Plugin "${name}" uses the Namespace "${name.split(".", 1)[0]}", which the engine reserves.`,
      );
    }
    const configured = options.configure?.[name];
    const candidates = [
      ...(refs.get(name) ?? []).filter((r) => r.config),
      ...(configured ? [{ referrer: APP, config: configured }] : []),
    ];
    const outermost = candidates.filter(
      (c) => !candidates.some((o) => outer(o.referrer, c.referrer)),
    );
    const texts = new Set(outermost.map((c) => JSON.stringify(c.config)));
    if (texts.size > 1) {
      const peers = outermost.map((c) => c.referrer || "the App");
      issue(
        "plugin/config-conflict",
        name,
        peers,
        `Plugin "${name}" is configured differently by ${peers.map((p) => `"${p}"`).join(" and ")}, and neither requires the other.`,
        "Configure it again in a Plugin that requires both, or in the App options.",
      );
    }
    const config = { ...plugin.defaults, ...outermost[0]?.config };
    const problem = notJson(config, "");
    if (problem) {
      issue(
        "plugin/config-not-json",
        name,
        [name],
        `Config of Plugin "${name}" is not JSON data: ${problem}.`,
        "Move behavior into a Registry Entry such as a System.",
      );
    }
    const referrers = (refs.get(name) ?? []).map((r) => r.referrer);
    return {
      plugin,
      config,
      requires: [...new Set(direct.get(name))],
      addedBy: referrers.includes(APP) ? "app" : `requires of ${referrers[0]}`,
    };
  });

  if (issues.length > 0) throw new AppBuildError(issues);
  return { plugins, graph, backends };
}

/** Why a value is not JSON data, naming where in it; undefined when it is. */
function notJson(value: unknown, path: string): Optional<string> {
  const at = path ? `"${path}"` : "it";
  if (value === null || typeof value === "string" || typeof value === "boolean") return undefined;
  if (typeof value === "number") return Number.isFinite(value) ? undefined : `${at} is ${value}`;
  if (Array.isArray(value)) {
    for (const [i, item] of value.entries()) {
      const problem = notJson(item, `${path}[${i}]`);
      if (problem) return problem;
    }
    return undefined;
  }
  if (typeof value === "object") {
    const proto = Object.getPrototypeOf(value);
    if (proto !== Object.prototype && proto !== null) {
      return `${at} is a ${(value as object).constructor?.name ?? "class instance"}`;
    }
    for (const [key, item] of Object.entries(value)) {
      const problem = notJson(item, path ? `${path}.${key}` : key);
      if (problem) return problem;
    }
    return undefined;
  }
  return `${at} is a ${typeof value}`;
}
