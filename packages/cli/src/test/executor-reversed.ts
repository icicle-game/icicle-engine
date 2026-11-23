import type {
  Executor as AnExecutor,
  ExecutorContext,
  SystemRun,
  TaskPoolRunner,
} from "@icicle-engine/core";

/** Runs a Schedule back to front as conflicts allow; `pool` takes each sliced, unpinned System Run. */
function reversed(ctx: ExecutorContext, kind: string, pool?: TaskPoolRunner): AnExecutor {
  return {
    kind,
    run(schedule) {
      const s = ctx.begin(schedule);
      const done = new Set<number>();
      while (done.size < s.systems.length) {
        for (let i = s.systems.length - 1; i >= 0; i--) {
          const r = s.systems[i] as SystemRun;
          if (done.has(i) || !r.after.every((j) => done.has(j))) continue;
          if (pool && r.sliced && !r.access.pinned) {
            r.start();
            pool.run(r);
            r.finish();
          } else r.run();
          done.add(i);
        }
      }
      s.end();
    },
    start: async () => {},
    dispose() {},
  };
}

/** A third-party Executor written from scratch, on the App Thread. */
export const Executor = (ctx: ExecutorContext): AnExecutor => reversed(ctx, "test.reversed");

/** A third-party Executor written from scratch that takes the App's Task Pool. */
export const Pooled = (ctx: ExecutorContext): AnExecutor =>
  reversed(ctx, "test.pooled", ctx.taskPool());

/** Not an ExecutorFactory. */
export const NotAFunction = { kind: "test.object" };
