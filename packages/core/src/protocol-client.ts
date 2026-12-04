/** The client side of the Inspection Protocol; it imports nothing else from the engine at runtime. */

import type { Nullable, Optional } from "@icicle-engine/types";
import type { UpscaleQuality, UpscalerKind } from "./upscale.ts";

export type { Nullable, Optional, UpscaleQuality, UpscalerKind };

/**
 * How a tool shows what an Asset Kind loads or an Importer reads; a tool shows its own for a part
 * left out, and for an icon or a hue it does not know.
 */
export interface AssetLook {
  /** The type's name in English, as `"Particle Field"`; a tool may show its own translation. */
  readonly label?: Optional<string>;
  /** An icon of the Editor's set, as `"material"`. */
  readonly icon?: Optional<string>;
  /** The Theme's asset type color: `scene`, `mesh`, `material`, `texture`, `animation`, `audio`, `vfx` or `script`. */
  readonly hue?: Optional<string>;
}

/**
 * Params and result of each Inspection Method, by name. Packages that register methods add theirs:
 * `declare module "@icicle-engine/core/protocol-client" { interface InspectionMethods { … } }`.
 */
export interface InspectionMethods {
  "rpc.discover": { params: Record<never, never>; result: OpenRpcDocument };
  /**
   * Reads a read method that takes `since` (like `world.changes`) now, then again after every Step
   * and write; each read that returns a non-empty list comes as an `rpc.notify` notification.
   */
  "rpc.subscribe": {
    params: { method: string; params?: Optional<JsonObject> };
    /** `result` is the first read; the notifications continue from its cursor. */
    result: { subscription: number; result: unknown };
  };
  "rpc.unsubscribe": { params: { subscription: number }; result: null };
  "app.info": {
    params: Record<never, never>;
    /** `paused` only when a Driver drives the App. */
    result: {
      /** The Instance Id: new for every App built, so an App rebuilt under the same appId has another. */
      instance: string;
      mode: "edit" | "play";
      seed: number;
      host?: Optional<string>;
      executor: string;
      threads: number;
      paused?: Optional<boolean>;
      /** The Steps the App has run. */
      frame: number;
      /** The simulated seconds those Steps covered. */
      time: number;
    };
  };
  // The Host answers host.* itself, on the same endpoint as its Apps.
  "host.apps": { params: Record<never, never>; result: readonly HostApp[] };
  "host.create_app": {
    /**
     * `scene` is a Project path loaded after start; `sceneFrom` is the appId of an App whose World
     * is saved in memory and loaded instead, never both. `paused` starts the App's Driver paused.
     */
    params: {
      appId: string;
      mode: "edit" | "play";
      scene?: Optional<string>;
      sceneFrom?: Optional<string>;
      paused?: Optional<boolean>;
      executor?: Optional<HostExecutor>;
    };
    result: HostApp;
  };
  "host.dispose_app": { params: { appId: string }; result: null };
  /**
   * Rebuilds the App from the current Game module with the same World, on `executor` when given;
   * on failure the old App stays.
   */
  "host.rebuild_app": {
    params: { appId: string; executor?: Optional<HostExecutor> };
    result: HostApp;
  };
  "host.project": { params: Record<never, never>; result: ProjectInfo };
  /** Opens the Project at `path` and starts its `main` App; fails without closing the current Project if `path` is not a Project. */
  "host.open_project": { params: { path: string }; result: ProjectInfo };
  /** Closes the open Project and disposes its Game Apps. */
  "host.close_project": { params: Record<never, never>; result: null };
  /**
   * Copies files at absolute `paths` into `folder`, a directory of the Project's assets or code by
   * its path from the Project root; `path` is each copy's Asset Path.
   */
  "host.import_files": {
    params: { paths: string[]; folder: string };
    result: {
      imported: { source: string; path: string }[];
      failed: { source: string; error: string }[];
    };
  };
  /**
   * Shows the file or directory at `path`, from the Project root or the user's Theme folder, in the
   * system's file manager.
   */
  "host.reveal": {
    params: { path: string; root?: Optional<"project" | "themes"> };
    result: null;
  };
  /** Opens the Script or Shader at an Asset Path in the code editor on the Host's screen. */
  "host.open_code": { params: { path: string }; result: null };
  /** The absolute paths the user picks in the system's file dialog: files, or one folder; none on cancel. */
  "host.pick_files": {
    params: { folder?: Optional<boolean>; multiple?: Optional<boolean> };
    result: { paths: string[] };
  };
  /** Hands the App a canvas on the page as Window `window`, then adds it as render.add_window does. */
  "host.add_window": { params: { appId: string; window: string }; result: null };
  /** Removes Window `window` as render.remove_window does, then frees its canvas. */
  "host.remove_window": { params: { appId: string; window: string }; result: null };
  /** The Host's native window, in logical pixels, and the App Window its input goes to. */
  "host.window": { params: Record<never, never>; result: HostWindowState };
  /**
   * Acts on the native window; `restore` takes it back from minimized, maximized or full screen,
   * `resize` takes `width` and `height` in logical pixels, and `start_move` / `start_resize` (with
   * `edge`) are done only while a pointer button is held.
   */
  "host.window_control": {
    params: {
      action:
        | "minimize"
        | "maximize"
        | "fullscreen"
        | "restore"
        | "close"
        | "resize"
        | "start_move"
        | "start_resize";
      width?: Optional<number>;
      height?: Optional<number>;
      edge?: Optional<"n" | "s" | "e" | "w" | "ne" | "nw" | "se" | "sw">;
    };
    result: { done: boolean };
  };
  /**
   * Hands the native window's keyboard and pointer to Window `window` of App `appId`; `rect` is
   * where that Window shows in the native window, in logical pixels.
   */
  "host.set_input_focus": {
    params: {
      appId: string;
      window: string;
      rect?: Optional<{ x: number; y: number; width: number; height: number }>;
    };
    result: null;
  };
  // A real-time Driver adds the next three.
  "app.pause": { params: Record<never, never>; result: { frame: number } };
  "app.resume": { params: Record<never, never>; result: { frame: number } };
  "app.step": {
    /** `frames` is 1 and `dt` 1/60 by default. */
    params: { frames?: Optional<number>; dt?: Optional<number>; hash?: Optional<boolean> };
    /** `time` is the seconds elapsed over every Step; `worldHash` is there only with `hash`. */
    result: { frame: number; time: number; worldHash?: Optional<string> };
  };
  "log.read": {
    params: {
      /** A cursor from an earlier read; 0 by default. */
      since?: Optional<number>;
      /** The lowest level to return. */
      level?: Optional<LogLevel>;
      source?: Optional<string>;
      limit?: Optional<number>;
    };
    /** `cursor` is where the next read continues. */
    result: { records: LogRecord[]; cursor: number };
  };
  "screen.print": {
    params: {
      text: string;
      /** A message with the same key is replaced in place. */
      key?: Optional<string>;
      /** Seconds, 2 by default; 0 until the next Step, null until replaced or cleared. */
      duration?: Optional<Nullable<number>>;
      /** White by default. */
      color?: Optional<ScreenColor>;
      /** The Window it shows in; every Window by default. */
      window?: Optional<string>;
    };
    result: Record<never, never>;
  };
  "screen.clear": {
    /** The message to remove; every message by default. */
    params: { key?: Optional<string> };
    result: { cleared: number };
  };
  /** Top first. */
  "screen.read": { params: Record<never, never>; result: { messages: ScreenMessage[] } };
  "perf.read": {
    /** Counters to read; all by default. */
    params: { names?: Optional<string[]> };
    result: {
      frame: number;
      /** Deterministic, so they can be asserted on. */
      counters: Record<string, number>;
      /** Step timings and concurrency ratios by category; empty without a Host clock. */
      timings: Record<string, Record<string, number>>;
    };
  };
  "perf.profile": { params: Record<never, never>; result: StepProfile };
  "perf.profiles": {
    params: {
      /** The `cursor` of the previous read; the oldest kept by default. */
      since?: Optional<number>;
      /** At least 1; 300 by default. */
      limit?: Optional<number>;
      /** Also give each Step's spans; false by default. */
      spans?: Optional<boolean>;
    };
    /** Kept Step Profiles from `since` on, oldest first; `cursor` is the Step number after the last one given. */
    result: { cursor: number; profiles: StepProfileEntry[] };
  };
  "world.hash": {
    /** `detail` adds each Entity and Resource, so two Worlds can be compared item by item. */
    params: { detail?: Optional<boolean> };
    result: { frame: number; hash: string; uncovered: readonly string[] } & Partial<WorldDetail>;
  };
  "world.query": {
    params: {
      /** Registered Component names every match has. */
      with: readonly string[];
      without?: Optional<readonly string[]>;
      /** Components to return values of; `with` by default. */
      select?: Optional<readonly string[] | "all">;
      /** At least 1; 100 by default. */
      limit?: Optional<number>;
      /** The `next` of the previous page. */
      cursor?: Optional<string>;
      /** Also give each match's Component names. */
      names?: Optional<boolean>;
    };
    /** Matches in World iteration order; `next` is there when more remain. */
    result: {
      total: number;
      entities: (EntityInfo & {
        components: ComponentValues;
        /** Every Component the Entity has, by registered name, sorted; only with `names`. */
        names?: readonly string[];
      })[];
      next?: string;
    };
  };
  "world.get_components": {
    /** All of the Entity's Components by default; ones it lacks are left out. */
    params: { entity: EntityRef; components?: Optional<readonly string[]> };
    result: EntityInfo & { components: ComponentValues };
  };
  "world.get_resources": {
    /** Every Resource by default. */
    params: { resources?: Optional<readonly string[]> };
    result: { resources: ComponentValues };
  };
  "world.apply": { params: { ops: readonly WorldOp[] }; result: Applied };
  "world.spawn_entity": { params: OpParams<"spawn">; result: AppliedOne };
  "world.insert_components": { params: OpParams<"insert">; result: AppliedOne };
  "world.remove_components": { params: OpParams<"remove">; result: AppliedOne };
  "world.mutate_components": { params: OpParams<"mutate">; result: AppliedOne };
  "world.despawn_entity": { params: OpParams<"despawn">; result: AppliedOne };
  "world.reparent_entity": { params: OpParams<"reparent">; result: AppliedOne };
  /** The copy of the Entity, which heads a copy of its subtree. */
  "world.duplicate": { params: { entity: EntityRef }; result: AppliedOne };
  "world.insert_resources": {
    params: { resources: ComponentValues };
    result: Omit<Applied, "results">;
  };
  "world.write_messages": {
    /** Systems read them in the next Step. */
    params: { message: string; values: readonly JsonObject[] };
    result: null;
  };
  "world.read_messages": {
    /** Reads unexpired Messages emitted in the current and previous Step, paginated by sequence cursor. */
    params: { message: string; since?: Optional<number>; limit?: Optional<number> };
    result: { values: JsonObject[]; cursor: number; dropped: number };
  };
  "world.hierarchy": {
    params: Record<never, never>;
    /** Every live Entity in Hierarchy order: each root in root order, then its subtree depth first, children in sibling order. */
    result: { order: number[] };
  };
  "world.changes": {
    /** Without `since`, returns no changes, only the cursor to read from next. */
    params: { since?: Optional<string>; components?: Optional<readonly string[]> };
    result: Changes;
  };
  "animation.preview": {
    /** A Scene Instance, a ready Animation Clip, and seconds into the clip. */
    params: { entity: EntityRef; clip: string; time: number };
    /** The time sampled, clamped to the clip, and the clip's duration, both in seconds. */
    result: { time: number; duration: number };
  };
  "animation.clear_preview": { params: Record<never, never>; result: null };
  /**
   * The App's pose preview and the state of the Scene Instance `entity` names. Without `since`, or
   * with a cursor of another state, `updates` holds the current one; otherwise it is empty.
   */
  "animation.preview_state": {
    params: { entity?: Optional<EntityRef>; since?: Optional<string> };
    result: { cursor: string; updates: PosePreviewState[] };
  };
  "animation.clip_keys": {
    /** A ready Animation Clip. */
    params: { clip: string };
    result: {
      /** The clip's canonical reference. */
      clip: string;
      /** Seconds. */
      duration: number;
      /** By Target Id, ascending. */
      targets: readonly {
        target: number;
        /** The Animation Target's name path in the imported scene, when the clip records it. */
        targetPath?: Optional<string>;
        /** The Property Paths its Channels drive, sorted. */
        paths: readonly string[];
        /** Every key time of its Channels, ascending, without repeats, in seconds. */
        times: readonly number[];
      }[];
    };
  };
  "animation.clip_channels": {
    /** A ready Animation Clip, and a second to sample each Channel at. */
    params: { clip: string; at?: Optional<number> };
    result: {
      /** The clip's canonical reference. */
      clip: string;
      /** Seconds. */
      duration: number;
      /** The name path of each Target Id the clip records. */
      targetPaths?: Optional<Readonly<Record<string, string>>>;
      /** By Target Id, then Property Path. */
      channels: readonly {
        target: number;
        path: string;
        interpolation: "step" | "linear" | "cubicSpline";
        /** Seconds, strictly increasing. */
        times: readonly number[];
        /** Each key's numbers one after another; a cubicSpline key is in-tangent, value, out-tangent. */
        values: readonly number[];
        /** The Channel's value at `at`, when given. */
        value?: Optional<readonly number[]>;
      }[];
    };
  };
  "vrm.preview_expressions": {
    /**
     * In Edit Mode, a VRM root that is a ready Scene Instance, and the whole Expression layer of
     * its pose preview: Expressions left out weigh 0; an empty list ends the layer.
     */
    params: { entity: EntityRef; weights: readonly { name: string; weight: number }[] };
    result: ExpressionState;
  };
  /**
   * A VRM root's Expressions. Without `since`, or with a cursor of another state, `updates` holds
   * the current one; otherwise it is empty. Null when the Entity is gone, not a VRM root, or its
   * VRM is not ready.
   */
  "vrm.expression_state": {
    params: { entity: EntityRef; since?: Optional<string> };
    result: { cursor: string; updates: Nullable<ExpressionState>[] };
  };
  "registry.schema": {
    params: Record<never, never>;
    /** JSON Schemas by registered name, with engine metadata under `x-icicle`. */
    result: {
      components: Readonly<Record<string, JsonObject>>;
      resources: Readonly<Record<string, JsonObject>>;
      messages: Readonly<Record<string, JsonObject>>;
    };
  };
  "registry.report": { params: Record<never, never>; result: RegistryReport };
  "schedule.report": { params: Record<never, never>; result: ScheduleReport };
  "scene.schema": { params: Record<never, never>; result: JsonObject };
  "scene.save": {
    /** A Project path to write the Scene to instead of returning it. */
    params: { path?: Optional<string> };
    /** `scene` without `path`, `path` with it. */
    result: { scene?: Optional<Scene>; path?: Optional<string>; uncovered: readonly string[] };
  };
  "scene.load": {
    /**
     * The Scene itself or the Project path of its file, one of the two. `replace` despawns every
     * Entity first; `additive` fails on a Scene Id the World already has.
     */
    params: { scene?: Optional<Scene>; path?: Optional<string>; mode: "replace" | "additive" };
    /** The spawned Entities in file order. */
    result: { entities: number[] };
  };
  /**
   * Writes the Entity's Components as a Component Snippet: Scene-encoded text. Without
   * `components`, every Component a Scene saves except icicle.SceneId and icicle.ChildOf.
   */
  "scene.copy_components": {
    params: { entity: EntityRef; components?: Optional<readonly string[]> };
    result: {
      text: string;
      /** The Component ids in the snippet, sorted. */
      components: readonly string[];
      /** Paths in the snippet of Entity fields left without a target, as theirs has no Scene Id. */
      unresolved: readonly string[];
    };
  };
  /**
   * Inserts a Component Snippet's Components, or only `components` of them, into every Entity
   * in one all-or-nothing write: each replaces the whole value, so fields it leaves out go back
   * to their default.
   */
  "scene.paste_components": {
    params: {
      entities: readonly EntityRef[];
      text: string;
      components?: Optional<readonly string[]>;
    };
    result: {
      inverse: readonly WorldOp[];
      cursor: string;
      /** Paths in the snippet of Entity fields left without a target, as no Entity here has their Scene Id. */
      unresolved: readonly string[];
    };
  };
  "asset.list": {
    /** Lists every file by default. */
    params: { prefix?: Optional<string> };
    /** Sorted by path. `id` is the file's Asset Id; `kind` the Asset Kind that claims an authored file. */
    result: { files: { path: string; id?: Optional<string>; kind?: Optional<string> }[] };
  };
  "asset.resolve": {
    /** A reference string by Asset Id or Asset Path, or a bare id or path, with a `#` name or not. */
    params: { ref: string };
    result: {
      /** The canonical reference, when an Asset Kind is known. */
      ref?: Optional<string>;
      id?: Optional<string>;
      /** With the `#` name given; absent when no file has the id. */
      path?: Optional<string>;
      kind?: Optional<string>;
      /** Where a file with the id was last, when none has it now. */
      lastPath?: Optional<string>;
    };
  };
  "asset.assign_ids": {
    /**
     * Only `paths` get ids, and no reference is rewritten; every file by default. `dryRun` only
     * lists. With `fix`, of files that came with one id the one with the shortest path keeps it.
     */
    params: {
      paths?: Optional<readonly string[]>;
      dryRun?: Optional<boolean>;
      fix?: Optional<boolean>;
    };
    result: {
      /** The files given an id; `copyOf` the file whose id it had as a copy, `restored` for the id it lost. */
      assigned: readonly {
        readonly path: string;
        readonly id: string;
        readonly copyOf?: Optional<string>;
        readonly restored?: Optional<true>;
      }[];
      /** The files whose ids it could not settle, and why. */
      problems: readonly { readonly path: string; readonly problem: string }[];
      /** The files whose references by path are by id now. */
      rewritten: readonly string[];
    };
  };
  /** A batch starts with the first request while none runs and ends when the last one finishes. */
  "asset.jobs": {
    params: Record<never, never>;
    result: {
      /** Requests reading their bytes: from Baked Data, a plain file, or an import of the source file. */
      importing: number;
      /** Requests decoding their bytes into the Asset's data. */
      baking: number;
      /** Requests of the running batch that finished; 0 between batches. */
      done: number;
      /** The requests of the running, or else the last, batch that failed. */
      failed: readonly { readonly path: string; readonly error: string }[];
    };
  };
  "asset.info": {
    /** A reference string, `"<Asset Kind>:<Asset Id>"` or `"<Asset Kind>:<Asset Path>"`. */
    params: { ref: string };
    result: {
      /** The canonical reference string. */
      ref: string;
      /** Its Asset Path with its `#` name; absent for an anonymous Asset, or when no file is known. */
      path?: Optional<string>;
      /** The Asset Id of its file. */
      id?: Optional<string>;
      handle: number;
      state: "loading" | "ready" | "failed" | "released";
      /** Counts the requests to load or reload it, and its releases. */
      generation: number;
      /** Whether the latest request has yet to take effect; until it does, `state` is the earlier result. */
      pending: boolean;
      error?: Optional<string>;
      /** For an imported Asset, the `id@version` of the Importer. */
      importer?: Optional<string>;
      /** The Import Settings it was imported with. */
      settings?: Optional<JsonValue>;
      /** The Asset Paths the import read. */
      dependencies?: Optional<string[]>;
      /** The names after `#` of the other Assets its source file imports to. */
      subAssets?: Optional<string[]>;
      /** What the import lost or approximated. */
      warnings?: Optional<string[]>;
      /** Whether its data came from the Import Cache instead of an import. */
      cached?: Optional<true>;
      /** Whether its data is from asset.preview, not from its file. */
      previewed?: Optional<true>;
      /** What its Asset Kind shows of a ready Asset's data, such as an Animation Clip's duration and Channels. */
      details?: Optional<JsonValue>;
    };
  };
  "asset.changes": {
    /** From the start by default. */
    params: { since?: Optional<number> };
    result: {
      /**
       * Each load or release that took effect, in order: `generation` is the request's. A rename of
       * one by path, as its file gets an Asset Id, gives the new `ref` and the old one as `from`.
       */
      events: {
        ref: string;
        handle: number;
        generation: number;
        event: "loaded" | "failed" | "reloaded" | "released" | "renamed";
        error?: Optional<string>;
        from?: Optional<string>;
      }[];
      cursor: number;
    };
  };
  "asset.file_changes": {
    /** From the start by default. */
    params: { since?: Optional<number> };
    result: {
      /**
       * The Asset Paths of the files added, changed or removed, in order, as the Asset Sources told
       * of them or the App wrote them; only the newest 1000 to 2000 are kept.
       */
      paths: string[];
      cursor: number;
    };
  };
  "asset.file": {
    /** A source file's Asset Path, without a `#` name. */
    params: { path: string };
    /** No `importer` and no import when no Importer claims the file. */
    result: {
      path: string;
      /** The file's Asset Id. */
      id?: Optional<string>;
      /** The Asset Kind that claims it, whose Asset the file itself is. */
      kind?: Optional<string>;
      /** The `id@version` of the Importer that claims it. */
      importer?: Optional<string>;
      /** Its Import Settings: the Importer's defaults overlaid with `<file>.import`, even ones the Importer rejects. */
      settings?: Optional<JsonValue>;
      /** Why the import failed. */
      error?: Optional<string>;
      /** The Asset Paths the import read. */
      dependencies?: Optional<string[]>;
      warnings?: Optional<string[]>;
      /**
       * Every Asset the import makes, in its order, then those requested of the file that it does
       * not make; `state` only for those requested.
       */
      assets: {
        ref: string;
        path: string;
        kind: string;
        state?: Optional<"loading" | "ready" | "failed" | "released">;
      }[];
    };
  };
  "asset.importers": {
    params: Record<never, never>;
    result: {
      importers: {
        id: string;
        version: number;
        /** File name endings it claims. */
        extensions: string[];
        /** Asset Kinds loaded through it. */
        produces: string[];
        look?: Optional<AssetLook>;
        /** JSON Schema of its Import Settings, the contents of `<file>.import`. */
        settings: JsonValue;
        defaults: JsonValue;
      }[];
    };
  };
  "asset.kinds": {
    params: Record<never, never>;
    result: {
      /** Every Asset Kind, with the file endings of its authored files, like `[".scene"]`. */
      kinds: { id: string; extensions: string[]; look?: Optional<AssetLook> }[];
    };
  };
  "asset.load": {
    params: { ref: string };
    /** `generation` is the latest request's: a new one, or the earlier one it found. */
    result: { handle: number; generation: number };
  };
  "asset.reload": {
    params: { ref: string };
    /** `generation` is the request's, which asset.info and asset.changes report once it takes effect. */
    result: { handle: number; generation: number };
  };
  "asset.release": {
    /**
     * A requested Asset's reference string; with `cascade`, each dependency its data loaded,
     * transitively, that nothing but Assets of this release refers to is released too.
     */
    params: { ref: string; cascade?: Optional<boolean> };
    /**
     * `generation` is the release's, which asset.changes reports once it takes effect. With
     * `cascade`, `released` lists the releases it queued: the Asset's first, then the rest by reference.
     */
    result: { handle: number; generation: number; released?: Optional<string[]> };
  };
  "asset.referrers": {
    /** A requested Asset's reference string. */
    params: { ref: string };
    /**
     * Entities in ascending order, each field holding the Asset, array items and Scene Instance
     * subtrees included; then Resource fields; then the Assets whose data loaded it.
     */
    result: {
      referrers: (
        | { entity: number; sceneId?: Optional<string>; component: string; field: string }
        | { resource: string; field: string }
        | { asset: string }
      )[];
    };
  };
  "asset.unreferenced": {
    /** A registered Asset Kind, failing with icicle.unknown_name otherwise; every kind by default. */
    params: { kind?: Optional<string> };
    /** The reference strings of the ready Assets nothing refers to, sorted. */
    result: { refs: string[] };
  };
  "asset.write": {
    /**
     * A file's Asset Path, and its contents: JSON, text or base64 bytes. JSON for a file an Asset Kind
     * authors, such as a `.scene` or `.material`, is written as that kind's canonical text, and JSON
     * for the `<file>.import` of a file an Importer claims as canonical TOML by its settings schema,
     * unchecked; other JSON is written as plain TOML to a file an Asset Kind claims, a `.import`,
     * `.uid` or `.toml`, and indented to any other.
     * References by path in the JSON are written by id. A file keeps its Asset Id; with `create`, it
     * gets a new one, and the write fails when the file exists.
     */
    params: {
      path: string;
      json?: Optional<JsonValue>;
      text?: Optional<string>;
      base64?: Optional<string>;
      create?: Optional<true>;
    };
    /** The reloads this queued: the requested Assets the file feeds, taking effect at the start of a Step. */
    result: { reloaded: { ref: string; generation: number }[] };
  };
  "asset.preview": {
    /** An authored Asset: `"<Asset Kind>:<path>"`, where the path is a file its kind claims. */
    params: { ref: string; json: JsonValue };
    /** Takes effect at the start of a Step, as a reload does; the file stays as it is. */
    result: { handle: number; generation: number };
  };
  "asset.read": {
    /** An authored Asset, Import Settings or `.json` file's Asset Path. */
    params: { path: string };
    /** The file parsed: a `.json` file as JSON, any other as TOML, without its Asset Id. */
    result: { json: JsonValue };
  };
  "asset.delete": {
    /** A file's Asset Path, or a directory's: every file under `<path>/`. */
    params: { path: string; dryRun?: Optional<boolean> };
    result: {
      /** Every file deleted, or that would be with dryRun; Import Settings files included. */
      deleted: string[];
      /**
       * References left in the remaining authored Assets, Import Settings and the Project Manifest
       * that name a deleted file.
       */
      broken: { file: string; ref: string }[];
      /** Lines of the Game's code that mention a deleted path; listed, never changed. */
      mentions: { file: string; line: number }[];
      /** The reloads this queued: requested Assets of the deleted files fail at the start of a Step. */
      reloaded: { ref: string; generation: number }[];
    };
  };
  "asset.configure": {
    /**
     * A source file's Asset Path, and a JSON Merge Patch of its Import Settings in effect: null
     * deletes a setting, and an object patches an array item by item, keyed by index. Writes
     * them to `<file>.import` as canonical TOML.
     */
    params: { path: string; patch: JsonObject };
    result: {
      /** The Import Settings in effect after the change. */
      settings: JsonValue;
      /** The reloads this queued: the file's requested Assets, taking effect at the start of a Step. */
      reloaded: { ref: string; generation: number }[];
    };
  };
  "asset.move": {
    /** A file's Asset Path, or a directory's (every file under `<from>/`); `to` names the new place. */
    params: { from: string; to: string };
    result: {
      /** Every file moved, Import Settings and files of ids included. */
      moved: { from: string; to: string }[];
      /** The Asset Paths of the files whose references or imports were rewritten, at their new place if moved. */
      rewritten: string[];
      /** Whether the Project Manifest's references were rewritten. */
      project: boolean;
      /** Lines of code and HTML that name a moved file in a way that is not rewritten; listed, never changed. */
      mentions: { file: string; line: number }[];
    };
  };
  "asset.copy": {
    /** A file's Asset Path and the new one of its copy. */
    params: { from: string; to: string };
    /** Every file copied, Import Settings files included. */
    result: { copied: { from: string; to: string }[] };
  };
  "asset.extract": {
    /** An imported Asset whose kind has an authored file format, like "icicle.material:models/hero.vrm#material/Skin"; `to` is the new file. */
    params: { ref: string; to: string };
    result: {
      path: string;
      /** Files whose references to `ref` now refer to `to`, as asset.move rewrites them: Asset Paths, and the Project Manifest's file name. */
      rewritten: string[];
      /** The source file's Import Settings after the remap, when one was set. */
      settings?: Optional<JsonValue>;
    };
  };
  "asset.broken_refs": {
    /** Only the files under this prefix, and then not the Project Manifest; every file by default. */
    params: { prefix?: Optional<string> };
    result: {
      broken: {
        /** The Asset Path of the file holding the reference, or the Project Manifest's file name. */
        file: string;
        /** The line of a file of the Game's code, 1-based. */
        line?: Optional<number>;
        /** For a file with a duplicate id, that id. */
        ref: string;
        reason:
          | "unknown_kind"
          | "unknown_id"
          | "duplicate_id"
          | "path_ref"
          | "missing_file"
          | "missing_asset"
          | "wrong_kind";
        /** The Asset Path of the file it names, or where its id was last. */
        path?: Optional<string>;
        /** The reference to write instead of one by path. */
        fix?: Optional<string>;
        /** For a duplicate id, every file with it; for a missing Asset, the names its file makes. */
        candidates?: Optional<readonly string[]>;
      }[];
    };
  };
  "volume.list": {
    params: Record<never, never>;
    result: {
      volumes: {
        entity: number;
        shape: "box" | "sphere" | "capsule";
        halfExtents: readonly [number, number, number];
        radius: number;
        halfHeight: number;
        priority: number;
        blendRadius: number;
        weight: number;
        channel: number;
        enabled: boolean;
        unbound: boolean;
        matrix: readonly number[];
        kinds: readonly string[];
      }[];
    };
  };
  "volume.query_point": {
    params: {
      point: readonly [number, number, number];
      channelMask?: Optional<number>;
      includeUnbound?: Optional<boolean>;
    };
    result: {
      volumes: {
        entity: number;
        priority: number;
        channel: number;
        distance: Nullable<number>;
        weight: number;
        unbound: boolean;
        kinds: readonly string[];
      }[];
    };
  };
  "volume.overlaps": {
    params: {
      volume?: Optional<EntityRef>;
      target?: Optional<EntityRef>;
    };
    result: {
      overlaps: { volume: number; target: number; channel: number }[];
    };
  };
  "volume.evaluate": {
    params: {
      entity: EntityRef;
      point: readonly [number, number, number];
    };
    result: {
      entity: number;
      distance: Nullable<number>;
      inside: boolean;
      weight: number;
      enabled: boolean;
      unbound: boolean;
    };
  };
}

/**
 * An Entity in params: its number in this run, or its Scene Id. In `world.apply`, `~<k>` is the
 * Entity that `ops[k]` of the same batch spawned.
 */
export type EntityRef = number | string;

/** What `vrm.expression_state` reads of a VRM root. */
export interface ExpressionState {
  readonly entity: number;
  /** The canonical reference of its `icicle.vrm` Asset. */
  readonly vrm: string;
  /** Whether `input` is the Edit Mode Expression preview's. */
  readonly preview: boolean;
  /** In the Asset's order, which is the order of `icicle.vrm.Expressions.weights`. */
  readonly expressions: readonly {
    readonly name: string;
    readonly isBinary: boolean;
    readonly overrideMouth: "none" | "block" | "blend";
    readonly overrideBlink: "none" | "block" | "blend";
    readonly overrideLookAt: "none" | "block" | "blend";
    /**
     * Clamped to [0, 1]: in Edit Mode, the preview's Expression layer, or 0 without one; in Play
     * Mode, `icicle.vrm.Expressions.weights`.
     */
    readonly input: number;
    /** After isBinary and the overrides, as Expressions are evaluated. */
    readonly effective: number;
  }[];
}

/**
 * The readiness of a Scene Instance (and any nested Scene Instances under it): `ready` once it has
 * spawned its current Scene; `loading` until then; `unavailable`, with why, when it has no Scene,
 * the Scene failed, or spawning it failed.
 */
export interface SceneInstanceState {
  readonly entity: number;
  readonly state: "loading" | "ready" | "unavailable";
  readonly reason?: Optional<string>;
}

/** What `animation.preview_state` reads. */
export interface PosePreviewState {
  /**
   * The last successful sample, while the subtree it posed has not been spawned again; seconds
   * clamped to the clip, and the clip's canonical reference.
   */
  readonly preview: Nullable<{
    readonly entity: number;
    readonly clip: string;
    readonly time: number;
    readonly duration: number;
  }>;
  /**
   * The Scene Instance asked about, or null when none was or it names no live Scene Instance.
   */
  readonly instance: Nullable<SceneInstanceState>;
}

/** An Entity in results: its number in this run and its Scene Id, if it has one. */
export interface EntityInfo {
  readonly entity: number;
  readonly sceneId?: Optional<string>;
}

/** Values by registered name; `entity` fields are Entity numbers, and on input also EntityRefs. */
export type ComponentValues = Readonly<Record<string, JsonValue>>;

/**
 * What the World Hash covers, item by item. Entities come in the World Hash's canonical order,
 * which depends only on content, so two Worlds compare by `id` however their Entities were
 * allocated. Values are as in a Scene, every field included, `entity` fields written as ids.
 */
export interface WorldDetail {
  readonly entities: readonly {
    /** The Scene Id, or `~<k>` for the k-th Entity in canonical order. */
    readonly id: string;
    readonly entity: number;
    /** The Entity's share of the World Hash: its values and the ranks of what it refers to. */
    readonly hash: string;
    readonly components: ComponentValues;
  }[];
  readonly resources: ComponentValues;
}

/** One way two World details differ; `a` or `b` is absent where that World lacks the item. */
export interface WorldDifference {
  /** The Entity's id: its Scene Id, or `~<k>` by canonical rank. */
  readonly entity?: string;
  readonly component?: string;
  readonly resource?: string;
  readonly field?: string;
  readonly a?: JsonValue;
  readonly b?: JsonValue;
}

const isRecord = (v: unknown): v is Record<string, JsonValue> =>
  typeof v === "object" && v !== null && !Array.isArray(v);

/**
 * Where two World details differ, down to the field: Entities by id (Scene Ids sort before
 * `~<k>`), then Resources.
 */
export function diffWorlds(a: WorldDetail, b: WorldDetail): WorldDifference[] {
  const out: WorldDifference[] = [];
  const walk = (at: WorldDifference, levels: readonly string[], x: unknown, y: unknown) => {
    if (JSON.stringify(x) === JSON.stringify(y)) return;
    const [level, ...rest] = levels;
    if (level === undefined || !isRecord(x) || !isRecord(y)) {
      out.push({
        ...at,
        ...(x !== undefined && { a: x as JsonValue }),
        ...(y !== undefined && { b: y as JsonValue }),
      });
      return;
    }
    for (const key of [...new Set([...Object.keys(x), ...Object.keys(y)])].sort())
      walk({ ...at, [level]: key }, rest, x[key], y[key]);
  };
  const byId = (d: WorldDetail) => Object.fromEntries(d.entities.map((e) => [e.id, e.components]));
  walk({}, ["entity", "component", "field"], byId(a), byId(b));
  walk({}, ["resource", "field"], a.resources, b.resources);
  return out;
}

/**
 * One write of `world.apply`. With `expect`, the op fails with `icicle.conflict` unless each named
 * Component holds the given fields (`{}`: just present; `null`: absent), or the Resource does; an
 * Entity it names that is gone is never held. Inverses have `restore`: when the op's Entity is
 * gone it does nothing, or with `expect` fails with `icicle.conflict`, and an Entity its values name
 * that is gone is none, but a parent has to be there.
 */
export type WorldOp =
  | {
      readonly op: "spawn";
      readonly components: ComponentValues;
      readonly sceneId?: Optional<string>;
      /** Also puts back what a despawn took from a Scene Instance, which takes no other Entity. */
      readonly restore?: Optional<boolean>;
    }
  | {
      readonly op: "despawn";
      readonly entity: EntityRef;
      readonly restore?: Optional<boolean>;
      readonly expect?: Optional<ComponentValues>;
    }
  | {
      readonly op: "insert";
      readonly entity: EntityRef;
      /** Omitted fields are zero, and omitted Entities none. */
      readonly components: ComponentValues;
      readonly restore?: Optional<boolean>;
      readonly expect?: Optional<ComponentValues>;
    }
  | {
      readonly op: "remove";
      readonly entity: EntityRef;
      readonly components: readonly string[];
      readonly restore?: Optional<boolean>;
      readonly expect?: Optional<ComponentValues>;
    }
  | {
      readonly op: "mutate";
      readonly entity: EntityRef;
      /** A JSON Merge Patch of each Component's value; an object patches an array item by item, keyed by index. */
      readonly components: ComponentValues;
      /**
       * Does nothing when its Entity or a Component is gone, whatever it expects. An expected Entity
       * that is gone is held by a field that names any that is gone.
       */
      readonly restore?: Optional<boolean>;
      readonly expect?: Optional<ComponentValues>;
    }
  | {
      readonly op: "reparent";
      readonly entity: EntityRef;
      /** The new parent; null makes it a root. */
      readonly parent: Nullable<EntityRef>;
      /** The sibling it goes before; null or omitted puts it last. */
      readonly before?: Optional<Nullable<EntityRef>>;
      /** Rewrites its Transform so its world placement stays as it was. */
      readonly keepWorldTransform?: Optional<boolean>;
      /**
       * Puts the Entity back among its siblings, also in a Scene Instance, last when `before` is gone
       * or no longer one of them.
       */
      readonly restore?: Optional<boolean>;
      readonly expect?: Optional<ComponentValues>;
    }
  | {
      readonly op: "set_resource";
      readonly resource: string;
      readonly value: JsonValue;
      /**
       * Keeps the fields left out. An expected Entity that is gone is held by a field that names any
       * that is gone.
       */
      readonly restore?: Optional<boolean>;
      readonly expect?: Optional<JsonValue>;
    };

type OpParams<K extends WorldOp["op"]> = Omit<Extract<WorldOp, { op: K }>, "op" | "restore">;

/** What `world.apply` did. */
export interface Applied {
  /** By op: the Entity it wrote to, or null for a Resource or a restore that did nothing. */
  readonly results: readonly Nullable<EntityInfo>[];
  /**
   * Ops that undo the batch, each expecting the values the batch left. An Entity they spawn again
   * is named by its `~k` in the ops after, so an inverse's own inverse undoes it again.
   */
  readonly inverse: readonly WorldOp[];
  /** The Change Feed cursor right after the batch. */
  readonly cursor: string;
}

/** What a single-op write did: `world.apply` with one op. */
export type AppliedOne = EntityInfo & Omit<Applied, "results">;

/** World changes since a cursor, in the order they happened. */
export interface Changes {
  readonly cursor: string;
  readonly structural: readonly {
    readonly kind: "spawn" | "despawn" | "insert" | "remove" | "reorder";
    readonly entity: number;
    /** On a spawn or despawn, the Entity's Scene Id when it has one. */
    readonly sceneId?: Optional<string>;
    readonly components: readonly string[];
  }[];
  /** Entities whose Components may hold new values; tracked per Chunk, so rows next to a write show up too. */
  readonly changed: readonly { readonly entity: number; readonly components: readonly string[] }[];
}

export interface RegistryReport {
  /** In registration order. */
  readonly plugins: readonly {
    readonly name: string;
    readonly config: JsonObject;
    readonly defaults: JsonObject;
    readonly requires: readonly string[];
    readonly provides: Nullable<string>;
    readonly addedBy: string;
  }[];
  readonly kinds: readonly { readonly id: string; readonly verbs: readonly string[] }[];
  readonly entries: readonly {
    readonly kind: string;
    readonly id: string;
    readonly plugin: string;
    readonly enabled: boolean;
    readonly overriddenBy: Nullable<string>;
    /** The replacing value's own id, when it differs from the entry's. */
    readonly replacement?: string;
    readonly before: readonly string[];
    readonly after: readonly string[];
  }[];
  readonly executor: ExecutorChoice;
  /** Provider of each Backend contract. */
  readonly backends: Readonly<Record<string, string>>;
  /** Changes whenever the resolved Plugins, their configs or the Registry would. */
  readonly hash: string;
}

/** The Executor an App runs with, and why. */
export interface ExecutorChoice {
  /** `single`, `parallel`, or the kind of a third-party Executor. */
  readonly kind: string;
  readonly reason: string;
  /** Task Pool Workers; only when the App has a Task Pool. */
  readonly workers?: number;
}

/** The most recent completed Step. With profiling disabled or no Host clock, both lists are empty. */
export interface StepProfile {
  readonly spans: readonly StepProfileSpan[];
  readonly schedules: readonly ScheduleProfile[];
}

/** One Step's Step Profile, as `perf.profiles` keeps it. */
export interface StepProfileEntry {
  /** Its Step number. */
  readonly step: number;
  /** `Time.frame` during the Step, as its log records carry; Edit Mode Steps all share one. */
  readonly frame: number;
  /** When the Step began, on the Host clock the spans use. */
  readonly startMs: number;
  /** The Step's wall time, its Schedules and the end of its Messages. */
  readonly wallMs: number;
  readonly schedules: readonly ScheduleProfile[];
  /** Only with `spans: true`. */
  readonly spans?: Optional<readonly StepProfileSpan[]>;
}

/** Executed work on one thread, such as a Task Pool task or a System Run on the App Thread. */
export interface StepProfileSpan {
  readonly schedule: string;
  /** Zero-based Schedule Run within this Step. */
  readonly iteration: number;
  readonly system: string;
  readonly position: number;
  /** App Thread or one-based Task Pool Worker number. */
  readonly thread: "app" | number;
  /** Milliseconds on the App Thread's Host clock. */
  readonly startMs: number;
  readonly endMs: number;
}

/** One Schedule's totals across its Schedule Runs in the Step. */
export interface ScheduleProfile {
  readonly schedule: string;
  readonly wallMs: number;
  readonly workMs: number;
  /** Work divided by wall time, or zero when the wall time is zero. */
  readonly concurrency: number;
  readonly criticalPathMs: number;
  /** The longest chain of conflicting System Runs in each iteration, joined in iteration order. */
  readonly criticalPath: readonly string[];
}

export interface ScheduleReport {
  /** In the Step's main sequence. */
  readonly schedules: readonly {
    readonly id: string;
    readonly systems: readonly {
      readonly id: string;
      readonly plugin: string;
      /** The Plugin whose Override won, if any. */
      readonly overriddenBy: Nullable<string>;
      readonly enabled: boolean;
      readonly sets: readonly string[];
      readonly before: readonly string[];
      readonly after: readonly string[];
      readonly read: readonly string[];
      readonly write: readonly string[];
      readonly exclusive: boolean;
      readonly pinned: boolean;
      /** Whether it runs in Edit Mode. */
      readonly edit: "run" | "skip";
      /** The Query parameter a sliced System is sliced by. */
      readonly parallel?: string;
      /** Maximum number of row ranges per Chunk for the sliced Query, one when omitted. */
      readonly slicePartitions?: number;
    }[];
    /** Pairs of enabled Systems whose Access conflicts; they run one after the other in linear order. */
    readonly conflicts: readonly (readonly [string, string])[];
    /** Conflicting pairs ordered only by registration order, not by any constraint. */
    readonly ambiguities: readonly (readonly [string, string])[];
  }[];
  /** Changes whenever the frozen schedules would. */
  readonly hash: string;
}

export type LogLevel = "debug" | "info" | "warn" | "error";

/** One log record; it has no wall time, so the same inputs give the same log. */
/** sRGB, each 0 to 1. */
export type ScreenColor = readonly [r: number, g: number, b: number];

/** A text shown over the picture of the App's Windows. */
export interface ScreenMessage {
  readonly key?: Optional<string>;
  readonly text: string;
  readonly color: ScreenColor;
  /** The Window it shows in; every Window when absent. */
  readonly window?: Optional<string>;
  /** Seconds it still shows; null until it is replaced or cleared. */
  readonly remaining: Nullable<number>;
}

export interface LogRecord {
  /** Steps run before it was written. */
  readonly frame: number;
  readonly level: LogLevel;
  /** A System's registered name, a Plugin's Namespace, or `host`. */
  readonly source: string;
  readonly msg: string;
  readonly data?: Optional<JsonValue>;
}

export type JsonValue = null | boolean | number | string | readonly JsonValue[] | JsonObject;
export interface JsonObject {
  readonly [key: string]: JsonValue;
}

/** One Entity of a Scene: its Scene Id, or `~<rank>` for an Entity without one. */
export interface SceneEntity {
  readonly id: string;
  /** Values by registered Component name. */
  readonly components: Readonly<Record<string, JsonValue>>;
}

/** A Scene file's contents; Entities are listed in the order they spawn. */
export interface Scene {
  readonly format: "icicle.scene@1";
  /** The version of each Component the file uses. */
  readonly components: Readonly<Record<string, number>>;
  readonly resourceVersions?: Readonly<Record<string, number>>;
  /** State Resource values by registered name. */
  readonly resources?: Readonly<Record<string, JsonValue>>;
  readonly entities: readonly SceneEntity[];
}

/** What calling a method may do: read state, write World, asset or file data, or control how the App runs. */
export type Effect = "read" | "write" | "control";

/** The effect of a call with `params`: its method's, or write when a read method gets one of its `writeParams`. */
export function callEffect(
  effect: Effect,
  writeParams: Optional<readonly string[]>,
  params: unknown,
): Effect {
  if (effect !== "read") return effect;
  const given = params as Optional<Nullable<Record<string, unknown>>>;
  return writeParams?.some((name) => given?.[name] !== undefined) ? "write" : "read";
}

/** What `rpc.discover` returns: an OpenRPC 1.3 document with methods sorted by name. */
export interface OpenRpcDocument {
  readonly openrpc: string;
  readonly info: { readonly title: string; readonly version: string };
  readonly methods: readonly {
    readonly name: string;
    readonly summary: string;
    readonly paramStructure: "by-name";
    readonly params: readonly {
      readonly name: string;
      readonly required: boolean;
      readonly schema: object;
    }[];
    readonly result: { readonly name: string; readonly schema: object };
    readonly "x-icicle-effect": Effect;
    /** The params of a read method that make a call with one of them a write. */
    readonly "x-icicle-write-params"?: Optional<readonly string[]>;
    /** The Plugin that added the method. */
    readonly "x-icicle-plugin": string;
  }[];
}

type Params<M> = M extends keyof InspectionMethods
  ? InspectionMethods[M] extends { params: infer P }
    ? P
    : never
  : unknown;
type Result<M> = M extends keyof InspectionMethods
  ? InspectionMethods[M] extends { result: infer R }
    ? R
    : never
  : unknown;

/** The params of an `rpc.notify` notification: a subscription's new read, or the error that ended it. */
export interface RpcNotify {
  readonly subscription: number;
  readonly result?: unknown;
  readonly error?: { readonly kind: string; readonly message: string };
}

/**
 * The Executor a Host Method builds an App on: a built-in one, or a third-party ExecutorFactory's
 * address, whose module is relative to the Project root.
 */
export type HostExecutor =
  | "auto"
  | "single"
  | "parallel"
  | { readonly module: string; readonly export: string };

/** One of the Host's Apps, as `host.apps` lists it. */
export interface HostApp {
  readonly appId: string;
  readonly mode: "edit" | "play";
  /** `editor` for the Editor App, which runs the Editor's Plugin instead of the Game. */
  readonly role: "game" | "editor";
  /** The Game module the App was built from. */
  readonly game: string;
  /** The kind of the Executor the App runs, as `app.info` gives it. */
  readonly executor: string;
  /** 0 when created; each successful rebuild adds 1. */
  readonly generation: number;
  /** The Instance Id of the App's current build, as its `app.info` gives it. */
  readonly instance: string;
  /** Whether its Driver steps it or has paused it. */
  readonly status: "running" | "paused";
  /** Why the last rebuild failed; the App kept running its earlier build. */
  readonly lastError?: string;
  /**
   * How often the Game's source files changed since this build loaded them, files saved together
   * counting once; left out for none, and by a Host that does not watch them.
   */
  readonly codeChanges?: number;
}

/** The Host's native window, as `host.window` gives it. */
export interface HostWindowState {
  /** Logical pixels. */
  readonly width: number;
  readonly height: number;
  readonly scaleFactor: number;
  readonly maximized: boolean;
  readonly minimized: boolean;
  readonly fullscreen: boolean;
  /** Whether the OS gives the native window keyboard focus. */
  readonly focused: boolean;
  /** The App Window the native window's keyboard and pointer go to. */
  readonly inputFocus: { readonly appId: string; readonly window: string };
}

/** The notification a Host sends each client that can take one when its Apps change. */
export interface HostAppsChanged {
  readonly method: "host.apps_changed";
  readonly params: { readonly apps: readonly HostApp[] };
}

/** `project.icicle` in the Project root; its paths are relative to that root. */
export interface ProjectManifest {
  readonly format: "icicle.project@2";
  /** An `icicle.script:` reference, by Asset Id, to the Game module: its default export is the Game's Plugin. */
  readonly game: string;
  /** The directory of the Project's assets. */
  readonly assets: string;
  /** The directory of the Game's code. */
  readonly code: string;
  /** An `icicle.scene:` reference, by Asset Id, to the `.scene` file the Project opens with. */
  readonly startScene?: string;
  /** Project-wide settings, such as import defaults. */
  readonly settings?: JsonObject;
}

/** A Project as a Host has it open: its Project Manifest, and where its Game and start Scene are now. */
export interface ProjectInfo extends ProjectManifest {
  /** The Project path of the Game module; absent when there is none. */
  readonly gamePath?: string;
  /** The Project path of the start Scene's file, for `scene.load` and `host.create_app`; absent when there is none. */
  readonly startScenePath?: string;
}

/** The Endpoint File's path in the Project root. */
export const endpointFile = ".icicle/endpoint.json";

/** What a source file's name ends with in the name of its Import Settings file. */
export const importSettingsSuffix = ".import";
/** What a file of code's name ends with in the name of the file that holds its Asset Id. */
export const assetIdSuffix = ".uid";
/** What a Scene file's name ends with. */
export const sceneSuffix = ".scene";
/** What a Material file's name ends with. */
export const materialSuffix = ".material";
/** What a VFX file's name ends with. */
export const vfxSuffix = ".vfx";
/** What an Animation Clip file's name ends with. */
export const animationClipSuffix = ".anim";

/** What the Endpoint File holds: where a server running the Project's Apps serves them. */
export interface EndpointFile {
  readonly format: "icicle.endpoint@1";
  /** The Inspection Protocol endpoint without an appId; `<url>/<appId>` reaches one App. */
  readonly url: string;
  /** The appIds it serves, the latest last. */
  readonly apps: readonly string[];
}

/**
 * Sends one JSON-RPC message and resolves to the response, or to nothing for notifications. A
 * transport that can cancel a request stops it once `signal` aborts.
 */
export type Send = (message: string, signal?: AbortSignal) => Promise<Optional<string>>;

export interface InspectionClientOptions {
  /**
   * Milliseconds to wait for each answer before the call fails with `icicle.timeout`, for every
   * method or by method name; Infinity waits for ever. 60 s by default: twice the Relay's own wait,
   * so its more telling timeout comes first, yet an App stuck in a Step fails a call within a
   * minute instead of the five an HTTP client may wait. Give a call that may rightly take long,
   * like `render.ready` on a CPU adapter, more by name.
   */
  readonly timeout?: number | ((method: string) => number);
}

export interface InspectionClient {
  /** Calls one Inspection Method; rejects with an IcicleError when the App answers with an error. */
  call<M extends string>(method: M, params?: Params<M>): Promise<Result<M>>;
}

export function createInspectionClient(
  send: Send,
  { timeout = 60_000 }: InspectionClientOptions = {},
): InspectionClient {
  let next = 0;
  return {
    async call(method, params) {
      const id = ++next;
      const ms = typeof timeout === "number" ? timeout : timeout(method);
      const abort = new AbortController();
      let timer: Optional<ReturnType<typeof setTimeout>>;
      const late = new Promise<never>((_, reject) => {
        if (ms === Infinity) return;
        const fail = () => {
          reject(
            new IcicleError("icicle.timeout", `No answer to ${method} within ${ms} ms.`, {
              hint: "The App may be stuck in a Step; give a call that rightly takes long a longer timeout.",
            }),
          );
          abort.abort();
        };
        // setTimeout fires at once past 2^31 - 1 ms.
        timer = setTimeout(fail, Math.min(ms, 2 ** 31 - 1));
      });
      const message = JSON.stringify({ jsonrpc: "2.0", id, method, params });
      const response = await Promise.race([send(message, abort.signal), late]).finally(() =>
        clearTimeout(timer),
      );
      const { result, error } = JSON.parse(response as string);
      if (error)
        throw new IcicleError(error.data?.kind, error.message, { ...error.data, code: error.code });
      return result;
    },
  };
}

/** The JSON-RPC error code of each engine error kind; any other kind gets -32010. */
const codes: Readonly<Record<string, number>> = {
  "icicle.parse_error": -32700,
  "icicle.invalid_request": -32600,
  "icicle.method_not_found": -32601,
  "icicle.invalid_params": -32602,
  "icicle.busy": -32000,
  "icicle.unknown_name": -32001,
  "icicle.no_entity": -32002,
  "icicle.forbidden": -32003,
  "icicle.bad_state": -32004,
  "icicle.gpu": -32005,
  "icicle.conflict": -32006,
  "icicle.method_failed": -32010,
};

export interface IcicleErrorDetails {
  /** JSON-RPC error code; by default the one of the error's kind. */
  readonly code?: Optional<number>;
  readonly hint?: Optional<string>;
  /** Where in the params the problem is, like `items[0].name`. */
  readonly path?: Optional<string>;
  /** Close matches for a name that was not found. */
  readonly candidates?: Optional<readonly string[]>;
  readonly details?: unknown;
}

/** An error with a stable `kind` to branch on; it travels as a JSON-RPC error with the same fields. */
export class IcicleError extends Error {
  readonly code: number;
  readonly kind: string;
  readonly hint?: string;
  readonly path?: string;
  readonly candidates?: readonly string[];
  readonly details?: unknown;
  constructor(kind: string, message: string, data: IcicleErrorDetails = {}) {
    super(message);
    this.name = "IcicleError";
    this.kind = kind;
    this.code = data.code ?? codes[kind] ?? -32010;
    if (data.hint !== undefined) this.hint = data.hint;
    if (data.path !== undefined) this.path = data.path;
    if (data.candidates !== undefined) this.candidates = data.candidates;
    if (data.details !== undefined) this.details = data.details;
  }
}
