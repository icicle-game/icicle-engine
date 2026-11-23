import {
  type Changes,
  createInspectionClient,
  type HostApp,
  type InspectionClient,
  type InspectionMethods,
  type Send,
} from "@icicle-engine/core/protocol-client";
import { computed, type ReadonlySignal, signal } from "@preact/signals";
import { assetBrowser } from "./asset-browser.ts";
import { entityTree } from "./entity-tree.ts";
import { inspector } from "./inspector.ts";
import type { Session } from "./panels.tsx";
import { clearPosePreview, posePreview } from "./pose-preview.ts";
import { recoveryPath, sceneFile } from "./scene-file.ts";
import { undoStack } from "./undo-stack.ts";

/**
 * Opens a client of the App `appId`, or of the Host alone without one, on the same endpoint
 * agents reach through the Relay; `notify` receives its notifications.
 */
export type Connect = (
  appId?: string,
  options?: { readonly notify?: (message: string) => void },
) => Send;

export interface AppSessions {
  /** The Host's Apps, as `host.apps_changed` last listed them. */
  readonly apps: ReadonlySignal<readonly HostApp[]>;
  /** The App the Editor shows: the Play App while there is one, else the Edit App. */
  readonly shown: ReadonlySignal<string>;
  /** The Session of the App shown, once it has loaded. */
  readonly session: ReadonlySignal<Session | undefined>;
  /** The Edit App's Session, once it has loaded. */
  readonly edit: ReadonlySignal<Session | undefined>;
  /**
   * Whether the Edit App was rebuilt, or created again, on new Game code since the Play App was
   * created: the Play App runs the earlier code until it stops.
   */
  readonly playOutdated: ReadonlySignal<boolean>;
  /**
   * Creates the Edit App on the Scene file `path`, the Project's start Scene by default; with
   * `recover`, on its recovery Scene where there is one. Resolves to whether it recovered.
   */
  open(options?: { path?: string | undefined; recover?: boolean }): Promise<boolean>;
  /** Plays the Edit World as it is now in a new Play App. */
  play(): Promise<void>;
  /**
   * Disposes the Play App, even one stuck in a Step, within 2 s; the Edit App is as it was. Its
   * asset browser makes no more calls, and the App answers those it made first unless it answers
   * nothing for 1.5 s.
   */
  stop(): Promise<void>;
  /** Pauses the Play App's Driver, resumes it, or steps the paused App once. */
  control(method: "app.pause" | "app.resume" | "app.step"): Promise<void>;
}

/** Where the Edit World goes for the Play App to load it. */
const playScene = ".icicle/editor/play.scene.json";

/** How long an App that answers nothing takes to count as stuck in a Step, in milliseconds. */
const notResponding = 2000;
const after = <T>(ms: number, value: T) =>
  new Promise<T>((resolve) => setTimeout(resolve, ms, value));

/**
 * How long Stop waits on an `app.info` a Play App leaves unanswered before disposing it: with the
 * 100 ms before it, 1.5 s, which leaves the rest of the 2 s for the dispose and the Editor's update.
 */
const unansweredOnStop = 1400;

/** Waits for `done` as long as the App answers: one `app.info` it leaves unanswered means it is stuck. */
async function whileAnswering(client: InspectionClient, done: Promise<void>): Promise<void> {
  let finished = false;
  void done.then(() => {
    finished = true;
  });
  for (;;) {
    // With no call in flight `done` wins at once, and the App is asked nothing.
    await Promise.race([done, after(100, undefined)]);
    if (finished) return;
    const answered = client.call("app.info", {}).then(
      () => true,
      () => true,
    );
    if (!(await Promise.race([answered, after(unansweredOnStop, false)]))) return;
  }
}

/**
 * The Editor's Apps, each with a Session of its own that follows it through rebuilds; every
 * change to them comes from the Host's `host.apps_changed`, so what agents do shows too.
 */
export function appSessions(connect: Connect, report: (error: Error) => void): AppSessions {
  const apps = signal<readonly HostApp[]>([]);
  const sessions = signal<ReadonlyMap<string, Session>>(new Map());
  const shown = computed(() => (apps.value.some((a) => a.appId === "play") ? "play" : "edit"));
  /** Each App's build the Editor follows, by Instance Id, and who hears its subscriptions' results. */
  const feeds = new Map<
    string,
    { instance: string; listeners: Map<number, (result: unknown) => void> }
  >();
  const clients = new Map<string, InspectionClient>();
  /** The Scene file the Edit App was created on, and whether from its recovery Scene. */
  let opened: { path: string | undefined; recovered: boolean } = {
    path: undefined,
    recovered: false,
  };
  /** The Edit App's Instance Id when the Play App was created from it. */
  const playedFrom = signal<string | undefined>(undefined);
  /** The Instance Id of the Edit App told to stop rendering, while it is hidden. */
  let hidden: string | undefined;

  const host = createInspectionClient(
    connect(undefined, {
      notify: (message) => {
        const { method, params } = JSON.parse(message);
        if (method === "host.apps_changed") follow(params.apps);
      },
    }),
  );

  /** One client per App, kept across its rebuilds. */
  function clientOf(appId: string): InspectionClient {
    let client = clients.get(appId);
    if (!client) {
      client = createInspectionClient(
        connect(appId, {
          notify: (message) => {
            const { method, params } = JSON.parse(message);
            if (method === "rpc.notify" && params.result) {
              feeds.get(appId)?.listeners.get(params.subscription)?.(params.result);
            }
          },
        }),
      );
      clients.set(appId, client);
    }
    return client;
  }

  function follow(list: readonly HostApp[]): void {
    apps.value = list;
    const edit = list.find((a) => a.appId === "edit")?.instance;
    const playing = list.some((a) => a.appId === "play");
    if (!playing) playedFrom.value = undefined;
    else if (edit !== undefined && playedFrom.value === undefined) {
      playedFrom.value = edit;
      sessions.value.get("edit")?.preview?.cancelPending();
      clearPosePreview(clientOf("edit")).catch(report);
    }
    // The Edit App is hidden during Play; each new build of it renders until told otherwise.
    if (edit !== undefined && (playing ? hidden !== edit : hidden !== undefined)) {
      hidden = playing ? edit : undefined;
      clientOf("edit").call("render.set_enabled", { enabled: !playing }).catch(report);
    }
    for (const appId of feeds.keys()) {
      if (!list.some((a) => a.appId === appId)) {
        feeds.delete(appId);
        const next = new Map(sessions.value);
        next.get(appId)?.preview?.dispose();
        next.delete(appId);
        sessions.value = next;
      }
    }
    for (const app of list) {
      if (feeds.get(app.appId)?.instance !== app.instance) void attach(app);
    }
  }

  /** Loads a Session of the App's current build; its subscriptions went with any earlier build. */
  async function attach({ appId, instance }: HostApp): Promise<void> {
    const client = clientOf(appId);
    const feed = { instance, listeners: new Map<number, (result: unknown) => void>() };
    // Subscribes this build; its subscriptions go with it.
    const subscribe: Session["subscribe"] = async (method, listener, params) => {
      const current = () => feeds.get(appId) === feed;
      if (!current()) return () => {};
      const { subscription, result } = await client.call("rpc.subscribe", { method, params });
      if (current()) {
        feed.listeners.set(subscription, listener as (result: unknown) => void);
        if (params !== undefined) listener(result as InspectionMethods[typeof method]["result"]);
      }
      return () => {
        feed.listeners.delete(subscription);
        if (current()) client.call("rpc.unsubscribe", { subscription }).catch(report);
      };
    };
    const tree = entityTree(client);
    const inspect = inspector(client);
    const earlier = sessions.value.get(appId);
    const edit = sessions.value.get("edit");
    // The Selection, by Scene Id: from the App's earlier build, or from the Edit App into Play.
    const selected = (earlier ?? edit)?.inspect.selected.value?.sceneId;
    feeds.set(appId, feed);
    earlier?.preview?.dispose();
    // A Game stuck in a Step answers nothing; the Host still disposes its App at once.
    const stuck = setTimeout(() => {
      if (feeds.get(appId) === feed) report(new Error(`The App "${appId}" is not responding.`));
    }, notResponding);
    try {
      const { components: schemas } = await client.call("registry.schema");
      // The Edit App's Scene file, kept across its rebuilds; a Play App plays that Scene, and
      // its changes are not the file's.
      const scene =
        earlier?.scene ??
        (appId === "edit"
          ? await sceneFile(client, opened.path, { report, recovered: opened.recovered })
          : (edit?.scene ?? (await sceneFile(client, undefined, { report }))));
      // Subscribed before the first read, so no change falls between the two.
      await subscribe("world.changes", (changes: Changes) => {
        tree.apply(changes).catch(report);
        inspect.apply(changes).catch(report);
        if (appId === "edit") scene.changed().catch(report);
      });
      // A change to this build before the subscription is in no feed; the World Hash shows it.
      if (appId === "edit") await scene.changed();
      await tree.load();
      if (selected !== undefined) await inspect.select(selected);
      if (feeds.get(appId) !== feed) return;
      // A Play App's own Undo stack goes with it; the Edit App's lasts through its rebuilds.
      const undo = earlier?.undo ?? undoStack(client);
      const assets = earlier?.assets ?? assetBrowser(client);
      sessions.value = new Map(sessions.value).set(appId, {
        client,
        subscribe,
        tree,
        inspect,
        assets,
        schemas,
        undo,
        scene,
        preview:
          appId === "edit"
            ? posePreview(
                client,
                (entity, receive) => subscribe("animation.preview_state", receive, { entity }),
                instance,
              )
            : undefined,
        report,
      });
    } catch (e) {
      if (feeds.get(appId) === feed) report(e as Error);
    } finally {
      clearTimeout(stuck);
    }
  }

  return {
    apps,
    shown,
    session: computed(() => sessions.value.get(shown.value)),
    edit: computed(() => sessions.value.get("edit")),
    playOutdated: computed(
      () =>
        playedFrom.value !== undefined &&
        apps.value.find((a) => a.appId === "edit")?.instance !== playedFrom.value,
    ),
    async open({ path: reopen, recover = false } = {}) {
      const { startScene } = await host.call("host.project");
      const path = reopen ?? startScene;
      const create = (scene: string | undefined) =>
        host.call("host.create_app", { appId: "edit", mode: "edit", scene });
      // A new App, not a load into this one: that keeps the World Hash it had before the crash.
      opened = { path, recovered: true };
      if (
        recover &&
        (await create(recoveryPath(path)).then(
          () => true,
          () => false,
        ))
      )
        return true;
      opened = { path, recovered: false };
      await create(path);
      return false;
    },
    async play() {
      await clientOf("edit").call("scene.save", { path: playScene });
      await host.call("host.create_app", { appId: "play", mode: "play", scene: playScene });
    },
    async stop() {
      const play = sessions.value.get("play");
      if (play) await whileAnswering(play.client, play.assets.close());
      await host.call("host.dispose_app", { appId: "play" });
    },
    async control(method) {
      await clientOf("play").call(method, {});
    },
  };
}
