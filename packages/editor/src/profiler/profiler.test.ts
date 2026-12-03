import {
  builtinTheme,
  DEFAULT_THEME_ID,
  resolveDesignTokens,
  type ThemeDefinition,
  type UiNode,
} from "@icicle-engine/ui";
import { describe, expect, test } from "vitest";
import type { AppSession } from "../app-session.ts";
import type { BuildContext } from "../build-context.ts";
import { enUS } from "../i18n/en-US/index.ts";
import { formatters } from "../i18n/format.ts";
import { createProfiler } from "./profiler.ts";

function testCtx(): BuildContext {
  const theme = builtinTheme(DEFAULT_THEME_ID) as ThemeDefinition;
  return {
    t: resolveDesignTokens({ theme, density: "default", reduceMotion: false }),
    msg: enUS,
    fmt: formatters("en-US"),
    locale: "en-US",
    commandTooltip: (id) => ({ title: id }),
  };
}

function findNode(root: UiNode, key: string): UiNode | undefined {
  if (root.key === key) return root;
  for (const child of root.children ?? []) {
    const found = findNode(child, key);
    if (found) return found;
  }
  return undefined;
}

function textOf(node: UiNode | undefined): string {
  if (!node) return "";
  if (typeof node.text?.content === "string") return node.text.content;
  return (node.children ?? []).map(textOf).join(" ");
}

const flush = () => new Promise<void>((r) => setTimeout(r, 0));

interface MockSession {
  readonly session: AppSession;
  readonly calls: Array<{ readonly method: string; readonly params: unknown }>;
  replace(): void;
}

function createMockSession(
  id: string,
  handler: (method: string, params: unknown) => Promise<unknown>,
): MockSession {
  const listeners: (() => void)[] = [];
  const calls: Array<{ readonly method: string; readonly params: unknown }> = [];
  const session = {
    id,
    call(method: string, params?: unknown) {
      calls.push({ method, params });
      return handler(method, params);
    },
    onReplaced(fn: () => void) {
      listeners.push(fn);
    },
  } as unknown as AppSession;
  return {
    session,
    calls,
    replace() {
      for (const fn of listeners) fn();
    },
  };
}

describe("Editor Profiler Panel", () => {
  test("polls only when open, merges CPU/GPU profiles by step, and renders through Panel.build", async () => {
    let rebuilds = 0;
    let open = false;
    const mock = createMockSession("main", async (method) => {
      if (method === "perf.profiles") {
        return {
          cursor: 3,
          profiles: [
            {
              step: 1,
              frame: 1,
              startMs: 0,
              wallMs: 4.5,
              schedules: [
                {
                  schedule: "Update",
                  wallMs: 2.1,
                  workMs: 2.1,
                  concurrency: 1,
                  criticalPathMs: 2.1,
                  criticalPath: [],
                },
              ],
            },
            { step: 2, frame: 2, startMs: 16, wallMs: 8.2, schedules: [] },
          ],
        };
      }
      if (method === "render.gpu_profiles") {
        return {
          cursor: 3,
          passTiming: true,
          profiles: [
            {
              step: 1,
              ms: 3.1,
              passes: [
                {
                  id: "main/opaque",
                  feature: "icicle.opaque",
                  view: "main",
                  startMs: 0,
                  ms: 2.0,
                },
              ],
            },
          ],
        };
      }
      return {};
    });

    const panel = createProfiler({
      world: () => mock.session,
      sessions: [mock.session],
      isOpen: () => open,
      rebuild: () => {
        rebuilds++;
      },
    });
    const ctx = testCtx();

    // Closed / background tab: frame() performs zero RPC calls.
    panel.frame?.(1 / 60, 0);
    await flush();
    expect(mock.calls).toEqual([]);
    expect(findNode(panel.build(ctx), "profiler-empty")).toBeDefined();

    // Open: frame() polls both profiles and renders bars + breakdown.
    open = true;
    panel.frame?.(1 / 60, 200);
    await flush();
    expect(rebuilds).toBe(1);
    expect(mock.calls.map((c) => c.method)).toEqual(["perf.profiles", "render.gpu_profiles"]);

    const tree = panel.build(ctx);
    const bars = findNode(tree, "profiler-bars")?.children ?? [];
    expect(bars.map((b) => b.key)).toEqual(["bar-1", "bar-2"]);
    // Default active frame is the latest step (step 2).
    expect(textOf(findNode(tree, "profiler-summary"))).toContain("8.20");

    // Clicking bar-1 selects step 1 and shows its CPU schedule + GPU pass breakdown.
    bars[0]?.onClick?.({} as never);
    const selectedTree = panel.build(ctx);
    expect(textOf(findNode(selectedTree, "profiler-summary"))).toContain("4.50");
    expect(textOf(findNode(selectedTree, "profiler-summary"))).toContain("3.10");
    expect(textOf(findNode(selectedTree, "cpu-Update"))).toContain("2.10 ms");
    expect(textOf(findNode(selectedTree, "gpu-main/opaque"))).toContain("2.00 ms");

    // opened() clears recorded history.
    await panel.opened?.();
    expect(findNode(panel.build(ctx), "profiler-empty")).toBeDefined();
  });

  test("keeps bars sorted by step when late GPU Frame Profiles arrive out of order", async () => {
    let pollNum = 0;
    const mock = createMockSession("main", async (method) => {
      if (method === "perf.profiles") {
        pollNum++;
        if (pollNum === 1) {
          return {
            cursor: 6,
            profiles: [
              { step: 3, frame: 3, startMs: 32, wallMs: 5.0, schedules: [] },
              { step: 5, frame: 5, startMs: 64, wallMs: 7.0, schedules: [] },
            ],
          };
        }
        return { cursor: 6, profiles: [] };
      }
      if (method === "render.gpu_profiles") {
        if (pollNum === 1) return { cursor: 1, passTiming: true, profiles: [] };
        // Late GPU frames arrive for steps 4 and 2 after steps 3 and 5 were already recorded.
        return {
          cursor: 6,
          passTiming: true,
          profiles: [
            { step: 4, ms: 4.0, passes: [] },
            { step: 2, ms: 2.0, passes: [] },
          ],
        };
      }
      return {};
    });

    const panel = createProfiler({
      world: () => mock.session,
      sessions: [mock.session],
      isOpen: () => true,
      rebuild: () => {},
    });
    const ctx = testCtx();

    panel.frame?.(1 / 60, 0);
    await flush();
    panel.frame?.(1 / 60, 200);
    await flush();

    const bars = findNode(panel.build(ctx), "profiler-bars")?.children ?? [];
    expect(bars.map((b) => b.key)).toEqual(["bar-2", "bar-3", "bar-4", "bar-5"]);
  });

  test("resets cursors on AppSession.onReplaced and drops stale replies racing Clear or replacement", async () => {
    let resolvePendingCpu: ((v: unknown) => void) | undefined;
    let phase = 0;
    const mock = createMockSession("main", (method) => {
      if (method === "perf.profiles") {
        if (phase === 0) {
          return Promise.resolve({
            cursor: 10,
            profiles: [{ step: 10, frame: 10, startMs: 0, wallMs: 6.0, schedules: [] }],
          });
        }
        if (phase === 1) {
          return new Promise((r) => {
            resolvePendingCpu = r;
          });
        }
        return Promise.resolve({
          cursor: 1,
          profiles: [{ step: 1, frame: 1, startMs: 0, wallMs: 2.5, schedules: [] }],
        });
      }
      if (method === "render.gpu_profiles") {
        return Promise.resolve({ cursor: phase === 0 ? 10 : 1, passTiming: false, profiles: [] });
      }
      return Promise.resolve({});
    });

    const panel = createProfiler({
      world: () => mock.session,
      sessions: [mock.session],
      isOpen: () => true,
      rebuild: () => {},
    });
    const ctx = testCtx();

    // Initial poll records step 10 with cursor 10.
    panel.frame?.(1 / 60, 0);
    await flush();
    expect(findNode(panel.build(ctx), "bar-10")).toBeDefined();

    // Start a slow second poll, then click Clear before it resolves.
    phase = 1;
    panel.frame?.(1 / 60, 200);
    const clearBtn = panel.actions?.(ctx).find((a) => a.key === "profiler-clear");
    expect(clearBtn).toBeDefined();
    clearBtn?.onClick?.({} as never);
    expect(findNode(panel.build(ctx), "profiler-empty")).toBeDefined();

    // Stale reply resolves after Clear: must NOT repopulate cleared frames!
    resolvePendingCpu?.({
      cursor: 11,
      profiles: [{ step: 11, frame: 11, startMs: 16, wallMs: 9.0, schedules: [] }],
    });
    await flush();
    expect(findNode(panel.build(ctx), "profiler-empty")).toBeDefined();

    // Next poll sends no stale `since` cursor.
    phase = 2;
    panel.frame?.(1 / 60, 400);
    await flush();
    const lastPerfCall = mock.calls.filter((c) => c.method === "perf.profiles").at(-1);
    expect(lastPerfCall).toBeDefined();
    expect((lastPerfCall?.params as { since?: number } | undefined)?.since).toBeUndefined();
    expect(findNode(panel.build(ctx), "bar-1")).toBeDefined();

    // AppSession.onReplaced (same appId `"main"` after reload/rebuild) clears frames and cursors!
    mock.replace();
    expect(findNode(panel.build(ctx), "profiler-empty")).toBeDefined();

    panel.frame?.(1 / 60, 600);
    await flush();
    const afterReplaceCall = mock.calls.filter((c) => c.method === "perf.profiles").at(-1);
    expect(afterReplaceCall).toBeDefined();
    expect((afterReplaceCall?.params as { since?: number } | undefined)?.since).toBeUndefined();
  });
});
