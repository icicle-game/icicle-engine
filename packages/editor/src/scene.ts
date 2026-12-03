import { endsIn, type Nullable, type Optional, sceneSuffix, schema } from "@icicle-engine/core";
import type { Call } from "./app-session.ts";
import type { AssetCatalogue } from "./assets/catalogue.ts";
import type {
  CommandContext,
  CommandRegistry,
  SelectionStore,
  Toast,
} from "./commands/registry.ts";
import type { Messages } from "./i18n/en-US/index.ts";
import { baseName } from "./paths.ts";
import type { EditorState } from "./protocol.ts";
import { NO_SELECTION } from "./selection/selection.ts";
import type { UndoStack } from "./undo.ts";

/** Where the Editor keeps the World of a Scene with unsaved changes, should the Editor not close cleanly. */
export interface RecoveryStore {
  /** The recovery file's text; nothing when there is none. */
  read(): Promise<Optional<string>>;
  write(text: string): Promise<void>;
  remove(): Promise<void>;
}

const KIND = "icicle.scene";
/** How often the recovery file catches up with a changed Scene. */
const RECOVERY_MS = 2000;
const EMPTY_SCENE = { format: "icicle.scene@1", components: {}, entities: [] };

export interface SceneSessionOptions {
  /** The Project directory the Editor has open; none leaves it without a Project. */
  readonly project: Optional<string>;
  /** The Scene file `main` started from, when the Editor was told one; the Project's start Scene by default. */
  readonly startedFrom?: Optional<() => Optional<string>>;
  readonly recovery: Optional<RecoveryStore>;
  /** Calls a method of the edited App. */
  readonly call: Call;
  readonly assets: AssetCatalogue;
  readonly undo: UndoStack;
  /** Cancels the gestures under way; resolves once their values are written back. */
  readonly cancelGestures: () => Promise<void>;
  readonly selection: SelectionStore;
  toast(toast: Toast): void;
  rebuild(): void;
}

export interface SceneSession {
  /** What `editor.state` says of the Project and the Scene. */
  state(): Pick<EditorState, "project" | "scene">;
  /** Whether unsaved changes from a prior session wait to be restored or discarded. */
  recoveryPending(): boolean;
  /**
   * What the header shows: the Project's name, the Scene's with its folder when another has its name,
   * and its path and Asset Id; none without a Project.
   */
  view(): Optional<{
    project: string;
    scene: (msg: Messages) => string;
    data: readonly string[];
    dirty: boolean;
  }>;
  /** The Scene's name; none without a Project. */
  name(msg: Messages): Optional<string>;
  contextKeys(): { projectOpen: boolean; sceneOpen: boolean; sceneDirty: boolean };
  /**
   * Reads the Project of `main` as it is now, none without one, and offers to restore a recovery
   * file a session left.
   */
  start(): Promise<void>;
  /** Whether what drops the Scene's changes may go on: at once without any, else after Save or Don't Save. */
  confirm(ctx: CommandContext): Promise<boolean>;
  /** Writes the recovery file when the Scene has changes it lacks, at most every 2 s. */
  frame(now: number): void;
  register(registry: CommandRegistry): void;
}

/** The path from the Project root `root` of the file at `path`; nothing outside it. */
function projectPathOf(path: Optional<string>, root: string): Optional<string> {
  const slashed = (p: string) => p.replaceAll("\\", "/").replace(/\/(\.\/)+/g, "/");
  const under = `${slashed(root).replace(/\/+$/, "")}/`;
  const file = path === undefined ? undefined : slashed(path);
  return file?.startsWith(under) ? file.slice(under.length) : undefined;
}

/** A path of a Scene file the Editor may write: inside the Project. */
const scenePath = (path: string) =>
  endsIn(path, sceneSuffix) && !/^\/|\\/.test(path) && !path.split("/").includes("..");

/**
 * The Project and the Scene the Editor edits in `main`: which file it came from, whether it has
 * changes since (by the Undo Stack's position when it was saved), the File menu's commands, and
 * a recovery save of the World every 2 s while it has changes.
 */
export function createSceneSession(options: SceneSessionOptions): SceneSession {
  const { call, undo, selection, recovery, toast, rebuild } = options;
  /** The directory of the Project's assets, once `host.project` answers. */
  let assets: Optional<string>;
  /** The Scene's Asset Path, null while it is Untitled, and the Undo Stack's position at its save. */
  let scene: Optional<{
    readonly path: Nullable<string>;
    /** The reference to its file, which follows the file where it moves. */
    readonly ref?: Optional<string>;
    readonly saved: number;
  }>;
  /** The recovery file found at start, until it is restored or discarded. */
  let pending: Optional<string>;
  /** The Undo Stack's position the recovery file holds. */
  let recovered: Optional<number>;
  let lastWrite = Number.NEGATIVE_INFINITY;
  let writing = false;

  const dirty = () => scene !== undefined && undo.position !== scene.saved;
  const at = (path: Nullable<string>, saved: number) => ({
    path,
    ...(path !== null && { ref: options.assets.refOf(KIND, path) }),
    saved,
  });
  const shownName = (msg: Messages) =>
    scene?.path ? options.assets.nameOf(scene.path) : msg.shell.untitledScene;
  const forget = () => {
    recovered = undefined;
    void recovery?.remove().catch(() => {});
  };
  /** The World is now what the file at `path` holds, or a new Untitled Scene. */
  const loaded = (path: Nullable<string>) => {
    scene = at(path, undo.position);
    forget();
    rebuild();
  };
  /** Loads a Scene into `main` in place of its World; the Undo Groups of the last one go. */
  const replace = async (params: object) => {
    await options.cancelGestures();
    await call("scene.load", { ...params, mode: "replace" });
    undo.clear();
    selection.set(NO_SELECTION);
  };
  const save = async (ctx: CommandContext, path: string): Promise<undefined> => {
    await call("scene.save", { path });
    loaded(path);
    ctx.status((m) => m.commands.savedScene({ name: options.assets.nameOf(path) }));
  };
  /** The Asset Path asked for, whose ending the user neither sees nor types. */
  const askPath = async (ctx: CommandContext): Promise<Optional<string>> => {
    const ended = (text: string) => (endsIn(text, sceneSuffix) ? text : text + sceneSuffix);
    const typed = await ctx.inputBox({
      placeholder: (m) => m.commands.sceneFileName,
      value: scene?.path ? options.assets.split(scene.path)[0] : `${assets}/scenes/untitled`,
      validate: (text) => (scenePath(ended(text)) ? undefined : (m) => m.commands.sceneFileInvalid),
    });
    return typed === undefined ? undefined : ended(typed);
  };
  /**
   * Whether to go on with what drops the Scene's changes: at once when it has none; else the user
   * saves first or drops them, if `offerSave`, or cancels.
   */
  async function goOn(ctx: CommandContext, offerSave: boolean): Promise<boolean> {
    if (!dirty()) return true;
    const choice = await ctx.quickPick({
      placeholder: (m) => m.commands.sceneUnsaved({ name: shownName(m) }),
      items: [
        ...(offerSave
          ? [{ id: "save", label: (m: Messages) => m.commands.save, value: true }]
          : []),
        {
          id: "discard",
          label: (m: Messages) =>
            offerSave ? m.commands.dontSave : m.commands.sceneDiscardRecovery,
          value: false,
        },
        { id: "cancel", label: (m: Messages) => m.commands.cancel, value: null },
      ],
    });
    if (choice === undefined || choice === null) return false;
    if (!choice) return true;
    const path = scene?.path ?? (await askPath(ctx));
    if (path === undefined) return false;
    await save(ctx, path);
    return true;
  }

  options.assets.onChanged(() => {
    if (!scene?.path) return;
    const moved = scene.ref === undefined ? undefined : options.assets.pathOf(scene.ref);
    scene = at(moved ?? scene.path, scene.saved);
    rebuild();
  });

  const needsProject = () =>
    assets === undefined ? (m: Messages) => m.commands.requiresProject : undefined;
  const needsChanges = () =>
    needsProject() ??
    (dirty() && scene?.path ? undefined : (m: Messages) => m.commands.requiresChanges);
  const notScenePath = `must be the Asset Path of a ${sceneSuffix} file, such as assets/scenes/main${sceneSuffix}`;
  const path = schema.raw<string>({ type: "string" }, (value, at) =>
    typeof value === "string" && scenePath(value) ? undefined : { path: at, message: notScenePath },
  );

  return {
    /** What `editor.state` says of the Project and the Scene. */
    state: (): Pick<EditorState, "project" | "scene"> => ({
      project:
        options.project !== undefined && assets !== undefined
          ? { path: options.project, name: baseName(options.project) }
          : null,
      scene: assets !== undefined && scene ? { path: scene.path, dirty: dirty() } : null,
    }),
    recoveryPending: () => pending !== undefined,
    /** What the header shows. */
    view: () =>
      options.project !== undefined && assets !== undefined
        ? {
            project: baseName(options.project),
            scene(msg) {
              const folder = scene?.ref && options.assets.shown(scene.ref).folder?.(msg);
              const name = shownName(msg);
              return folder ? msg.assets.inFolder({ name, folder }) : name;
            },
            data: scene?.path
              ? [scene.path, options.assets.idOf(scene.path)].filter((line) => line !== undefined)
              : [],
            dirty: dirty(),
          }
        : undefined,
    name: (msg) =>
      options.project !== undefined && assets !== undefined ? shownName(msg) : undefined,
    contextKeys: () => ({
      projectOpen: assets !== undefined,
      // main holds a Scene, even one that cannot be saved without a Project.
      sceneOpen: true,
      sceneDirty: dirty(),
    }),
    confirm: (ctx) => goOn(ctx, true),

    async start(): Promise<void> {
      assets = undefined;
      scene = undefined;
      pending = undefined;
      recovered = undefined;
      if (options.project === undefined) return rebuild();
      try {
        const manifest = await call("host.project");
        assets = manifest.assets;
        await options.assets.pull().catch(() => {});
        scene = at(
          projectPathOf(options.startedFrom?.(), options.project) ??
            manifest.startScenePath ??
            null,
          undo.position,
        );
      } catch {
        return;
      }
      pending = await recovery?.read().catch(() => undefined);
      if (pending !== undefined) {
        toast({
          kind: "info",
          text: (m) => m.commands.recovered,
          actions: ["scene.restore-recovery", "scene.discard-recovery"],
        });
      }
      rebuild();
    },

    /** Writes the recovery file when the Scene has changes it lacks, at most every 2 s. */
    frame(now: number): void {
      if (!recovery || writing || !dirty() || recovered === undo.position) return;
      if (now - lastWrite < RECOVERY_MS) return;
      writing = true;
      lastWrite = now;
      const at = undo.position;
      void call("scene.save", {})
        .then(async (saved) => {
          await recovery.write(JSON.stringify(saved.scene));
          recovered = at;
          // Saved or reloaded while it was written: the file is stale.
          if (!dirty()) forget();
        })
        .catch(() => {})
        .finally(() => {
          writing = false;
        });
    },

    register(registry: CommandRegistry): void {
      registry.register({
        id: "scene.new",
        title: (m) => m.commands.sceneNew,
        icon: "scene",
        enabled: needsProject,
        ask: async (ctx) => ((await goOn(ctx, true)) ? {} : undefined),
        async run() {
          await replace({ scene: EMPTY_SCENE });
          loaded(null);
        },
      });
      registry.register({
        id: "scene.open",
        title: (m) => m.commands.sceneOpen,
        icon: "folder-open",
        enabled: needsProject,
        params: schema.object({ path }),
        async ask(ctx) {
          await options.assets.pull();
          return ctx.quickPick({
            placeholder: (m) => m.commands.searchScenes,
            activeId: scene?.path ?? undefined,
            items: options.assets.items(KIND),
          });
        },
        // Run by a person, as from the Assets Panel, it asks before changes are dropped.
        async run(ctx, { path }: { path: string }) {
          if (ctx.interactive && !(await goOn(ctx, true))) return;
          await replace({ path });
          loaded(path);
        },
      });
      registry.register({
        id: "scene.save",
        title: (m) => m.commands.sceneSave,
        icon: "save",
        enabled: needsProject,
        params: schema.object({ path: schema.optional(path) }),
        async ask(ctx) {
          if (scene?.path) return {};
          const given = await askPath(ctx);
          return given === undefined ? undefined : { path: given };
        },
        async run(ctx, args?: Optional<{ path?: Optional<string> }>) {
          const to = args?.path ?? scene?.path;
          if (!to) throw new Error("The scene is Untitled; scene.save-as saves it to a path.");
          await save(ctx, to);
        },
      });
      registry.register({
        id: "scene.save-as",
        title: (m) => m.commands.sceneSaveAs,
        enabled: needsProject,
        params: schema.object({ path }),
        async ask(ctx) {
          const given = await askPath(ctx);
          return given === undefined ? undefined : { path: given };
        },
        run: (ctx, { path }: { path: string }) => save(ctx, path),
      });
      registry.register({
        id: "scene.revert",
        title: (m) => m.commands.sceneRevert,
        icon: "reset",
        enabled: needsChanges,
        ask: async (ctx) => ((await goOn(ctx, false)) ? {} : undefined),
        async run() {
          const from = scene?.path as string;
          await replace({ path: from });
          loaded(from);
        },
      });
      registry.register({
        id: "scene.restore-recovery",
        title: (m) => m.commands.sceneRestoreRecovery,
        palette: false,
        enabled: () => (pending === undefined ? (m) => m.commands.requiresChanges : undefined),
        async run() {
          await replace({ scene: JSON.parse(pending as string) });
          pending = undefined;
          // Untitled, so a save asks where rather than overwrite the file it may not come from.
          scene = { path: null, saved: -1 };
          recovered = undo.position;
          rebuild();
        },
      });
      registry.register({
        id: "scene.discard-recovery",
        title: (m) => m.commands.sceneDiscardRecovery,
        palette: false,
        enabled: () => (pending === undefined ? (m) => m.commands.requiresChanges : undefined),
        async run() {
          pending = undefined;
          await recovery?.remove();
        },
      });
    },
  };
}
