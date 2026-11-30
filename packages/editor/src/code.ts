import type { HostApp, Optional } from "@icicle-engine/core/protocol-client";
import { type AppSession, STATS_MS } from "./app-session.ts";
import { CommandError, type CommandRegistry, type Toast } from "./commands/registry.ts";
import type { Messages } from "./i18n/en-US/index.ts";

export interface GameCodeOptions {
  readonly main: AppSession;
  /** Whether main may be replaced now: not while playing, nor while a gesture edits it. */
  readonly ready: () => boolean;
  /** Why main cannot be rebuilt on demand; nothing when it can. */
  readonly refused: () => Optional<(msg: Messages) => string>;
  /** Cancels the gestures under way; resolves once their values are written back. */
  readonly cancelGestures: () => Promise<void>;
  readonly status: (receipt: (msg: Messages) => string) => void;
  readonly toast: (toast: Toast) => void;
  /** Closes the Toast with the key, if it is shown. */
  readonly dismiss: (key: string) => void;
}

export interface GameCode {
  /** Once an Editor frame: rebuilds main when the Host tells that the Game's code changed. */
  frame(now: number): void;
  /** Resolves once main runs the Game's code as it is now, cannot, or takes too long to. */
  current(): Promise<void>;
  register(registry: CommandRegistry): void;
}

const FAILED_KEY = "rebuild";
/** Milliseconds a rebuild under way is waited for. */
const BUILD_WAIT_MS = 5000;

const failed = (detail: string): Toast => ({
  kind: "error",
  text: (m) => m.commands.rebuildFailed,
  detail,
  actions: ["project.rebuild"],
  key: FAILED_KEY,
});

/**
 * Keeps main on the Game's code: each change the Host counts rebuilds it with its World as it is,
 * once nothing holds it off. Code that cannot be built leaves main as it is until it changes again.
 */
export function createGameCode(options: GameCodeOptions): GameCode {
  const { main, ready, refused, cancelGestures, status, toast, dismiss } = options;
  let polled = Number.NEGATIVE_INFINITY;
  let polling = false;
  /** The change last built, or that could not be. */
  let tried: Optional<string>;
  /** The last rebuild; it never rejects, nor ends while the Game's start does not. */
  let building: Promise<unknown> = Promise.resolve();
  const built = () =>
    Promise.race([building, new Promise((resolve) => setTimeout(resolve, BUILD_WAIT_MS))]);

  const listed = async () => (await main.call("host.apps")).find(({ appId }) => appId === main.id);
  const changeOf = (app: Optional<HostApp>) =>
    app?.codeChanges ? `${app.instance} ${app.codeChanges}` : undefined;

  async function rebuild(app: Optional<HostApp>): Promise<void> {
    tried = changeOf(app);
    await cancelGestures();
    try {
      await main.call("host.rebuild_app", { appId: main.id });
    } catch (e) {
      // None when another client's rebuild came first, or main is gone.
      const reason = (await listed())?.lastError;
      throw reason === undefined ? e : new CommandError((e as Error).message, failed(reason));
    }
    dismiss(FAILED_KEY);
    status((m) => m.commands.rebuilt);
  }
  async function follow(): Promise<void> {
    const app = await listed();
    const change = changeOf(app);
    if (change === undefined || change === tried || !ready()) return;
    building = rebuild(app).catch((e) => {
      if (e instanceof CommandError) toast(e.toast);
    });
  }

  return {
    frame(now) {
      if (polling || now - polled < STATS_MS) return;
      polled = now;
      polling = true;
      follow()
        .catch(() => {})
        .finally(() => {
          polling = false;
        });
    },
    async current() {
      await follow().catch(() => {});
      await built();
    },
    register(registry) {
      registry.register({
        id: "project.rebuild",
        title: (m) => m.commands.projectRebuild,
        icon: "reset",
        enabled: refused,
        async run() {
          await built();
          const made = rebuild(await listed());
          building = made.catch(() => {});
          await made;
          return undefined;
        },
      });
    },
  };
}
