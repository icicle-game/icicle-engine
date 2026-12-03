import { type JsonObject, type Optional, schema } from "@icicle-engine/core";
import type { UiNode, UiText } from "@icicle-engine/ui";
import type { BuildContext } from "./build-context.ts";
import {
  type CommandContext,
  CommandError,
  type CommandRegistry,
  type QuickPickItem,
} from "./commands/registry.ts";
import type { LayoutStore } from "./dock/dock.ts";
import type { Messages } from "./i18n/en-US/index.ts";
import type { MenuEntry } from "./menus/menu.ts";
import { baseName } from "./paths.ts";
import type { UserPreferenceStore } from "./preferences.ts";
import type { EditorState } from "./protocol.ts";
import type { RecoveryStore } from "./scene.ts";
import { startScreen } from "./start-screen.ts";

/** A Project as the Editor opened it: its real path and the Editor files it keeps in it. */
export interface OpenedProject {
  readonly path: string;
  /** `.icicle/editor/layout.toml`. */
  readonly layout?: Optional<LayoutStore>;
  /** `.icicle/editor/hierarchy.toml`. */
  readonly hierarchy?: Optional<LayoutStore>;
  /** `.icicle/editor/vfx-graph.toml`: where the VFX Graph's nodes were moved to. */
  readonly vfxGraph?: Optional<LayoutStore>;
  /** `.icicle/editor/assets.toml`: the Assets Panel's folder, view and Thumbnail size. */
  readonly assets?: Optional<LayoutStore>;
  /** `.icicle/editor/recovery.json`. */
  readonly recovery?: Optional<RecoveryStore>;
}

/** A Project to make: a copy of `template` in the new folder `<location>/<name>`. */
export interface NewProject {
  readonly template: string;
  readonly name: string;
  readonly location: string;
}

/** Where a Project can be published. */
export type PublishTarget = "desktop" | "web";

/** What `ProjectSession.publish` publishes the open Project into. */
export interface PublishProjectRequest {
  readonly target: PublishTarget;
  readonly outDir: string;
  readonly name?: Optional<string>;
  readonly bake?: Optional<boolean>;
}

/** What `ProjectSession.publish` wrote. */
export interface PublishProjectResult {
  readonly target: PublishTarget;
  readonly outputDir: string;
  readonly entry: string;
  readonly bakedAssets: number;
}

/**
 * Opens, makes, publishes and closes Projects for the Editor. Opening is not a Host Method: the
 * `cli` that runs the Editor drops the Game Apps, points the Host at the new directory and starts
 * its `main`.
 */
export interface ProjectSession {
  /** The Project Templates `create` copies, as `icicle new` does, in the order they show. */
  readonly templates: readonly string[];
  /** The user's home folder: where a new Project goes when no Project was opened yet. */
  readonly home: string;
  /** Replaces `main` with the Project at `dir`; fails, changing nothing, when it is no Project. */
  open(dir: string): Promise<OpenedProject>;
  /** The new Project's path; nothing when its folder is there and not empty. */
  create(project: NewProject): Promise<Optional<string>>;
  /** Drops `main`, so the Host has only the Editor App. */
  close(): Promise<void>;
  /** Of each path, whether it is there. */
  exists(paths: readonly string[]): Promise<readonly boolean[]>;
  /** The folder above `dir`, and the folders in it by path, for choosing one without a dialog. */
  browse(dir: string): Promise<{ readonly parent: Optional<string>; readonly folders: string[] }>;
  /** Publishes the open Project for `request.target` into `request.outDir`. */
  publish?(request: PublishProjectRequest): Promise<PublishProjectResult>;
  /** Shows a directory outside the Project, such as a published output folder, in the file manager. */
  revealPath?(path: string): Promise<void>;
}

/** A line of `recent.toml`: a Project's path and when it was last opened, as an ISO time. */
interface RecentProject {
  readonly path: string;
  readonly opened: string;
}

/** The most Recent Projects kept and shown. */
const MAX_RECENT = 12;
const PROJECT_NAME = /^[^\\/:*?"<>|]+$/;
const NOT_A_NAME = "must be a folder name, without slashes or other reserved characters";
/** The new Project's name until the user gives another. */
const DEFAULT_NAME = "my-game";
// biome-ignore lint/style/noRestrictedGlobals: Recent Projects keep when the user opened them, on the wall clock, never the World's time.
const Wall = Date;

const parentOf = (path: string) => path.slice(0, Math.max(0, path.search(/[\\/][^\\/]*$/)));

/** The shipped Project Templates' names and hints, by id. */
const shippedTemplates = (m: Messages): Record<string, Optional<[string, string]>> => ({
  "3d": [m.start.template3d, m.start.templateHint3d],
  "2d": [m.start.template2d, m.start.templateHint2d],
  "virtual-geometry": [m.start.templateVirtualGeometry, m.start.templateHintVirtualGeometry],
  "realtime-gi": [m.start.templateRealtimeGi, m.start.templateHintRealtimeGi],
  particles: [m.start.templateParticles, m.start.templateHintParticles],
  showcase: [m.start.templateShowcase, m.start.templateHintShowcase],
  crowd: [m.start.templateCrowd, m.start.templateHintCrowd],
  orrery: [m.start.templateOrrery, m.start.templateHintOrrery],
  swarm: [m.start.templateSwarm, m.start.templateHintSwarm],
  "physics-pile": [m.start.templatePhysicsPile, m.start.templateHintPhysicsPile],
});

/** A Project Template's name as the Start Screen shows it: its id unless the engine ships it. */
const templateName = (m: Messages, id: string) => shippedTemplates(m)[id]?.[0] ?? id;

export interface ProjectsHost {
  readonly session: ProjectSession;
  readonly preferences: Optional<UserPreferenceStore>;
  /** The path of the Project open; none on the Start Screen. */
  current(): Optional<string>;
  /**
   * Moves the Editor to the Project whose App `swap` puts in main's place, or to the Start Screen
   * for none, the gestures under way cancelled first.
   */
  moveTo(swap: () => Promise<Optional<OpenedProject>>): Promise<void>;
  /** Whether the Scene's changes may go: at once with none, else Save, Don't Save or Cancel. */
  goOn(ctx: CommandContext): Promise<boolean>;
  /** The Shortcuts of a command, for the Open… link. */
  keys(id: string): Optional<string>;
  run(id: string, args?: Optional<JsonObject>): void;
  rebuild(): void;
  /**
   * The folder the user picks in the system's file dialog, nothing when they cancel; none when the
   * Host has no file dialog, so the folders are walked in a Quick Pick instead.
   */
  readonly nativeFolder?: Optional<() => Optional<Promise<Optional<string>>>>;
}

export interface Projects {
  /** Reads `recent.toml`, and puts the Project open, if any, first in it. */
  load(): Promise<void>;
  /** Tells the Start Screen that `path`, given to open at start, is no Project. */
  failed(path: string): void;
  state(): EditorState["recentProjects"];
  /** Recent Projects ▸ of the Main Menu and the Project button: those still there, not the one open. */
  menu(): MenuEntry[];
  /** The Start Screen; `measure` cuts long paths in their middle. */
  build(ctx: BuildContext, measure?: Optional<(text: UiText) => number>): UiNode;
  register(registry: CommandRegistry): void;
}

/**
 * The Project commands, the Recent Projects kept in `recent.toml`, and the Start Screen that
 * shows while no Project is open.
 */
export function createProjects(host: ProjectsHost): Projects {
  const { session, preferences } = host;
  let recent: RecentProject[] = [];
  /** Whether each recent path was there when last looked at. */
  const found = new Map<string, boolean>();
  const form = {
    template: session.templates[0] ?? "3d",
    folder: DEFAULT_NAME,
    location: undefined as Optional<string>,
  };
  /** What the last open or create from the Start Screen failed on. */
  let problem: Optional<{ readonly text: (m: Messages) => string; readonly at: "form" | "list" }>;
  let hovered: Optional<string>;
  let publishing = false;
  let lastPublishedDir: Optional<string>;

  /** Where a new Project goes: as given, else beside the last one opened, else home. */
  const location = () => form.location ?? (recent[0] ? parentOf(recent[0].path) : session.home);
  /** A path as it shows: the home folder as `~`. */
  const tilde = (path: string) => {
    const rest = path.slice(session.home.length);
    return path.startsWith(session.home) && /^(?:$|[\\/])/.test(rest) ? `~${rest}` : path;
  };
  const save = () =>
    void preferences
      ?.writeSettings({ projects: recent.map((p) => ({ ...p })) }, "recent")
      .catch(() => {});
  async function look() {
    const there = await session.exists(recent.map((p) => p.path)).catch(() => []);
    for (const [i, p] of recent.entries()) found.set(p.path, there[i] ?? true);
    host.rebuild();
  }
  function remember(path: string) {
    recent = [
      { path, opened: new Wall(Wall.now()).toISOString() },
      ...recent.filter((p) => p.path !== path),
    ].slice(0, MAX_RECENT);
    found.set(path, true);
    save();
  }

  async function open(path: string, at: "form" | "list" = "list"): Promise<undefined> {
    await host.moveTo(async () => {
      let opened: OpenedProject;
      try {
        opened = await session.open(path);
      } catch (e) {
        const text = (m: Messages) => m.start.notAProject({ path });
        problem = { text, at };
        host.rebuild();
        throw new CommandError((e as Error).message, {
          kind: "error",
          text,
          detail: (e as Error).message,
        });
      }
      problem = undefined;
      remember(opened.path);
      return opened;
    });
    return undefined;
  }

  async function create(project: NewProject) {
    const path = await session.create(project);
    if (path === undefined) {
      const text = (m: Messages) => m.start.alreadyExists({ name: project.name });
      problem = { text, at: "form" };
      host.rebuild();
      throw new CommandError(`"${project.name}" is not empty in ${project.location}.`, {
        kind: "error",
        text,
      });
    }
    form.location = project.location;
    await open(path, "form");
    return { path };
  }

  /** Picks a folder by walking from `dir`: its first item uses the folder shown. */
  async function pickFolder(
    ctx: CommandContext,
    dir: string,
    use: (m: Messages, path: string) => string,
  ): Promise<Optional<string>> {
    const native = host.nativeFolder?.();
    if (native) return native;
    for (;;) {
      const { parent, folders } = await session
        .browse(dir)
        .catch(() => ({ parent: undefined, folders: [] }));
      const at = dir;
      const items: QuickPickItem<{ readonly use?: string; readonly go?: string }>[] = [
        { id: "use", label: (m) => use(m, at), icon: "check", value: { use: at } },
        ...(parent === undefined
          ? []
          : [
              {
                id: "..",
                label: (m: Messages) => m.commands.parentFolder,
                icon: "up" as const,
                value: { go: parent },
              },
            ]),
        ...folders.map((f) => ({
          id: f,
          label: baseName(f),
          icon: "folder" as const,
          value: { go: f },
        })),
      ];
      const picked = await ctx.quickPick({ placeholder: (m) => m.commands.searchFolders, items });
      if (picked === undefined) return undefined;
      if (picked.use !== undefined) return picked.use;
      dir = picked.go ?? dir;
    }
  }

  const shown = () =>
    recent.filter((p) => found.get(p.path) !== false && p.path !== host.current());
  const path = schema.string();

  return {
    async load() {
      const doc: JsonObject = (await preferences?.readSettings("recent").catch(() => ({}))) ?? {};
      const listed = Array.isArray(doc.projects) ? doc.projects : [];
      recent = listed
        .flatMap((p) => {
          const { path: at, opened } = (p ?? {}) as JsonObject;
          return typeof at === "string" && typeof opened === "string" ? [{ path: at, opened }] : [];
        })
        .slice(0, MAX_RECENT);
      const open = host.current();
      if (open !== undefined) remember(open);
      await look();
    },

    failed(at) {
      problem = { text: (m) => m.start.notAProject({ path: at }), at: "list" };
    },

    state: () =>
      recent.map((p) => ({
        path: p.path,
        name: baseName(p.path),
        opened: p.opened,
        exists: found.get(p.path) !== false,
      })),

    menu: () =>
      shown().map((p) => ({
        command: "project.open-recent",
        key: p.path,
        args: { path: p.path },
        label: () => baseName(p.path),
      })),

    build(ctx, measure) {
      const now = Wall.now();
      return startScreen(ctx, {
        templates: session.templates.map((id) => ({
          id,
          name: templateName(ctx.msg, id),
          hint: shippedTemplates(ctx.msg)[id]?.[1],
        })),
        template: form.template,
        name: form.folder,
        location: tilde(location()),
        problem: problem && { text: problem.text(ctx.msg), at: problem.at },
        recent: recent.map((p) => ({
          path: p.path,
          shown: tilde(p.path),
          name: baseName(p.path),
          when: ctx.fmt.ago(Wall.parse(p.opened), now),
          exists: found.get(p.path) !== false,
        })),
        hovered,
        openKeys: host.keys("project.open"),
        measure,
        pick(id) {
          form.template = id;
          host.rebuild();
        },
        setName(text) {
          form.folder = text;
        },
        setLocation(text) {
          form.location = text;
        },
        hover(at) {
          if (hovered === at) return;
          hovered = at;
          host.rebuild();
        },
        browse: () => host.run("project.browse-location"),
        create: () =>
          host.run("project.new", {
            template: form.template,
            name: form.folder,
            location: location(),
          }),
        open: () => host.run("project.open"),
        openRecent: (at) => host.run("project.open-recent", { path: at }),
        remove: (at) => host.run("project.remove-recent", { path: at }),
      });
    },

    register(registry) {
      const needsProject = () =>
        host.current() === undefined ? (m: Messages) => m.commands.requiresProject : undefined;
      registry.register({
        id: "project.open",
        title: (m) => m.commands.projectOpen,
        icon: "folder-open",
        params: schema.object({ path }),
        async ask(ctx) {
          const at = await pickFolder(ctx, location(), (m, p) =>
            m.commands.openFolder({ path: p }),
          );
          return at !== undefined && (await host.goOn(ctx)) ? { path: at } : undefined;
        },
        run: (_ctx, { path: at }: { path: string }) => open(at),
      });
      registry.register({
        id: "project.open-recent",
        title: (m) => m.commands.projectOpenRecent,
        params: schema.object({ path }),
        async ask(ctx) {
          const at = await ctx.quickPick({
            placeholder: (m) => m.commands.searchRecentProjects,
            items: shown().map((p) => ({
              id: p.path,
              label: baseName(p.path),
              tooltip: () => p.path,
              icon: "folder",
              value: p.path,
            })),
          });
          return at !== undefined && (await host.goOn(ctx)) ? { path: at } : undefined;
        },
        run: (_ctx, { path: at }: { path: string }) => open(at),
      });
      registry.register({
        id: "project.new",
        title: (m) => m.commands.projectNew,
        params: schema.object({
          template: schema.enum(...session.templates),
          name: schema.raw<string>({ type: "string" }, (value, at) =>
            typeof value === "string" && PROJECT_NAME.test(value)
              ? undefined
              : { path: at, message: NOT_A_NAME },
          ),
          location: schema.optional(schema.string()),
        }),
        async ask(ctx) {
          const template = await ctx.quickPick({
            placeholder: (m) => m.commands.pickTemplate,
            activeId: form.template,
            items: session.templates.map((id) => ({
              id,
              label: (m: Messages) => templateName(m, id),
              value: id,
            })),
          });
          if (template === undefined) return undefined;
          const name = await ctx.inputBox({
            placeholder: (m) => m.commands.projectName,
            value: form.folder,
            validate: (text) =>
              PROJECT_NAME.test(text) ? undefined : (m) => m.commands.projectNameInvalid,
          });
          if (name === undefined) return undefined;
          const at = await pickFolder(ctx, location(), (m, p) => m.commands.createIn({ path: p }));
          if (at === undefined || !(await host.goOn(ctx))) return undefined;
          return { template, name, location: at };
        },
        run: (_ctx, args: { template: string; name: string; location?: Optional<string> }) =>
          create({ ...args, location: args.location ?? location() }),
      });
      registry.register({
        id: "project.browse-location",
        title: (m) => m.commands.projectBrowseLocation,
        palette: false,
        async run(ctx) {
          if (!ctx.interactive) return undefined;
          const at = await pickFolder(ctx, location(), (m, p) => m.commands.createIn({ path: p }));
          if (at !== undefined) form.location = at;
          host.rebuild();
          return undefined;
        },
      });
      registry.register({
        id: "project.publish",
        title: (m) => m.commands.projectPublish,
        icon: "open-external",
        enabled() {
          const missing = needsProject();
          if (missing !== undefined) return missing;
          if (!session.publish) return (m) => m.commands.requiresPublish;
          if (publishing) return (m) => m.commands.publishInProgress;
          return undefined;
        },
        params: schema.object({
          target: schema.optional(schema.enum("desktop", "web")),
          outDir: schema.optional(schema.string()),
          name: schema.optional(
            schema.raw<string>({ type: "string" }, (value, at) =>
              typeof value === "string" && PROJECT_NAME.test(value)
                ? undefined
                : { path: at, message: NOT_A_NAME },
            ),
          ),
          bake: schema.optional(schema.boolean()),
        }),
        async ask(ctx) {
          const openPath = host.current();
          if (openPath === undefined || !(await host.goOn(ctx))) return undefined;
          const target = await ctx.quickPick<PublishTarget>({
            placeholder: (m) => m.commands.pickPublishTarget,
            items: [
              {
                id: "desktop",
                label: (m) => m.commands.publishTargetDesktop,
                keys: (m) => m.commands.publishTargetDesktopHint,
                icon: "game",
                value: "desktop",
              },
              {
                id: "web",
                label: (m) => m.commands.publishTargetWeb,
                keys: (m) => m.commands.publishTargetWebHint,
                icon: "space-world",
                value: "web",
              },
            ],
          });
          if (target === undefined) return undefined;
          const defaultName = baseName(openPath) || DEFAULT_NAME;
          const name = await ctx.inputBox({
            placeholder: (m) => m.commands.publishName,
            value: defaultName,
            validate: (text) =>
              PROJECT_NAME.test(text) ? undefined : (m) => m.commands.projectNameInvalid,
          });
          if (name === undefined) return undefined;
          const outDir = await pickFolder(ctx, parentOf(openPath) || openPath, (m, dir) =>
            m.commands.publishIn({ path: dir }),
          );
          if (outDir === undefined) return undefined;
          return { target, outDir, name };
        },
        async run(
          ctx,
          args: {
            target?: Optional<PublishTarget>;
            outDir?: Optional<string>;
            name?: Optional<string>;
            bake?: Optional<boolean>;
          } = {},
        ) {
          const openPath = host.current();
          if (openPath === undefined || !session.publish) return undefined;
          const target: PublishTarget = args.target ?? "desktop";
          const name = args.name ?? (baseName(openPath) || DEFAULT_NAME);
          const outDir = args.outDir ?? `${openPath}/release`;
          publishing = true;
          ctx.status((m) => m.commands.publishing({ name }));
          host.rebuild();
          try {
            const result = await session.publish({ target, outDir, name, bake: args.bake });
            lastPublishedDir = result.outputDir;
            ctx.status((m) => m.commands.published({ name }));
            ctx.toast({
              kind: "info",
              text: (m) => m.commands.publishedProject({ name }),
              detail: result.outputDir,
              ...(session.revealPath && { actions: ["project.reveal-published"] }),
            });
            return {
              target: result.target,
              outputDir: result.outputDir,
              entry: result.entry,
              bakedAssets: result.bakedAssets,
            };
          } catch (e) {
            const message = e instanceof Error ? e.message : String(e);
            throw new CommandError(message, {
              kind: "error",
              text: (m) => m.commands.publishFailed({ name }),
              detail: message,
            });
          } finally {
            publishing = false;
            host.rebuild();
          }
        },
      });
      registry.register({
        id: "project.reveal-published",
        title: (m) => m.commands.projectRevealPublished,
        icon: "reveal",
        palette: false,
        enabled: () =>
          lastPublishedDir === undefined || !session.revealPath
            ? (m) => m.commands.requiresFileManager
            : undefined,
        async run() {
          if (lastPublishedDir !== undefined && session.revealPath) {
            await session.revealPath(lastPublishedDir);
          }
        },
      });
      registry.register({
        id: "project.close",
        title: (m) => m.commands.projectClose,
        enabled: needsProject,
        ask: async (ctx) => ((await host.goOn(ctx)) ? {} : undefined),
        async run() {
          await host.moveTo(async () => {
            await session.close();
            return undefined;
          });
        },
      });
      registry.register({
        id: "project.remove-recent",
        title: (m) => m.commands.projectRemoveRecent,
        palette: false,
        params: schema.object({ path }),
        run(_ctx, { path: at }: { path: string }) {
          recent = recent.filter((p) => p.path !== at);
          if (hovered === at) hovered = undefined;
          save();
          host.rebuild();
        },
      });
    },
  };
}
