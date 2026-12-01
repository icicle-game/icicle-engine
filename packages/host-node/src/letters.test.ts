import {
  type App,
  createApp,
  type Executor,
  type ExecutorContext,
  type ExecutorFactory,
  type Host,
  importPlugin,
  query,
  read,
  type SystemRun,
  serveTaskWorker,
  type TaskPoolRunner,
} from "@icicle-engine/core";
import { afterEach, expect, test } from "vitest";
import { hook, ManyRuns, Runs } from "./fixtures/letters.ts";
import { nodeHost } from "./node-host.ts";

const address = {
  module: new URL("./fixtures/letters.ts", import.meta.url).href,
  export: "LettersPlugin",
};

afterEach(() => {
  delete hook.few;
});

/** A Host whose only Task Pool Worker is on the test's own thread and gets its messages when told. */
function sameThread() {
  const host = nodeHost();
  const worker = {
    died: (_reason: string) => {},
    mail: new Int32Array(new SharedArrayBuffer(8)),
    letters: new Float64Array(new SharedArrayBuffer(0)),
    held: [] as unknown[],
    /** Keeps messages until `deliver`. */
    hold: false,
    deliver: () => {},
  };
  host.spawnTaskWorker = () => {
    let toWorker: (m: unknown) => void = () => {};
    const toApp: ((m: unknown) => void)[] = [];
    worker.died = serveTaskWorker({
      postMessage: (m) => {
        for (const listener of toApp) listener(m);
      },
      onMessage: (listener) => {
        toWorker = listener;
      },
    });
    worker.deliver = () => {
      for (const m of worker.held.splice(0)) toWorker(m);
    };
    return {
      postMessage(m) {
        const { type, mail } = m as { type: string; mail: SharedArrayBuffer };
        if (type === "init") {
          worker.mail = new Int32Array(mail, 0, 2);
          worker.letters = new Float64Array(mail, 8);
        }
        if (worker.hold) worker.held.push(m);
        else toWorker(m);
      },
      onMessage: (listener) => toApp.push(listener),
      terminate() {},
    };
  };
  return { host, worker };
}

type Runner = (pool: TaskPoolRunner, few: SystemRun, many: SystemRun) => void;

/** Has `runner` run the Systems of the fixture, which are sliced, and itself all others. */
function executor(runner: Runner): ExecutorFactory {
  return (ctx: ExecutorContext): Executor => {
    const pool = ctx.taskPool();
    return {
      kind: "test.letters",
      run(schedule) {
        const s = ctx.begin(schedule);
        const of = (id: string) => s.systems.find((r) => r.id === id) as SystemRun;
        if (of("letters.few")) {
          runner(pool, of("letters.few"), of("letters.many"));
        }
        for (const r of s.systems) if (!r.id.startsWith("letters.")) r.run();
        s.end();
      },
      start: async () => {},
      dispose() {},
    };
  };
}

const counts = (app: App) => {
  const out = { few: [] as number[], many: [] as number[], timers: 0 };
  app.world.query(query([read(Runs)])).forEach((r) => {
    out.few.push(r.few);
    out.timers = Math.max(out.timers, r.timers);
  });
  app.world.query(query([read(ManyRuns)])).forEach((r) => {
    out.many.push(r.many);
  });
  return out;
};

/** An App with two Slices for `letters.few` and one for `letters.many`. */
async function start(host: Host, runner: Runner): Promise<App> {
  const app = createApp({
    plugins: [await importPlugin(address)],
    host,
    workers: 1,
    executor: executor(runner),
  });
  await app.start();
  for (let i = 0; i < 2 * 256; i++) app.world.spawn([Runs]);
  for (let i = 0; i < 256; i++) app.world.spawn([ManyRuns]);
  return app;
}

/** Each Slice a task of its own, waiting for each. */
const inTurn: Runner = (pool, few, many) => {
  for (const r of [few, many]) {
    const slices = r.start();
    for (let i = 0; i < slices; i++) pool.submit(r, i, i + 1);
    while (pool.completed(true).length === 0);
    r.finish();
  }
};
const all = (n: number, rows: number) => Array<number>(rows).fill(n);

test("a Task Pool Worker that gets a message while a letter given before it is unread runs the letter first", async () => {
  const { host, worker } = sameThread();
  let late = false;
  const app = await start(host, (pool, few, many) => {
    if (!late) return inTurn(pool, few, many);
    few.start();
    many.start();
    worker.hold = true;
    // It waits as the letter is given, and lets its thread rest before it reads the letter.
    Atomics.store(worker.mail, 1, 1);
    pool.submit(few, 0, 2);
    Atomics.store(worker.mail, 1, 0);
    expect(worker.held).toEqual([]);
    pool.submit(many, 0, 1);
    expect(worker.held.map((m) => (m as { type: string }).type)).toEqual(["run"]);
    worker.hold = false;
    worker.deliver();
    for (let done = 0; done < 2; ) done += pool.completed(false).length;
    few.finish();
    many.finish();
  });
  try {
    app.step(1 / 60);
    late = true;
    app.step(1 / 60);
    expect(counts(app)).toMatchObject({ few: all(2, 512), many: all(2, 256) });
  } finally {
    await app.dispose();
  }
});

test("a Task Pool Worker that ends in a task runs no letter after it", async () => {
  const { host, worker } = sameThread();
  let runs = 0;
  let ends = false;
  const app = await start(host, (pool, few, many) => {
    if (!ends) return inTurn(pool, few, many);
    few.start();
    many.start();
    worker.hold = true;
    pool.submit(few, 0, 1);
    pool.submit(few, 1, 2);
    worker.hold = false;
    worker.deliver();
    while (pool.completed(true).length === 0);
  });
  try {
    app.step(1 / 60);
    ends = true;
    hook.few = () => {
      runs++;
      worker.died("it called close()");
    };
    expect(() => app.step(1 / 60)).toThrow(
      'System "letters.few" failed: Task Pool Worker 1 died: it called close()',
    );
    expect(runs).toBe(1);
  } finally {
    await app.dispose();
  }
});

test("a letter that a Task Pool Worker cannot open fails the Step, and the Worker goes on", async () => {
  const { host, worker } = sameThread();
  let garble = false;
  const app = await start(host, (pool, few, many) => {
    if (!garble) return inTurn(pool, few, many);
    few.start();
    many.start();
    worker.hold = true;
    pool.submit(few, 0, 2);
    worker.hold = false;
    // No such System in the Schedule.
    for (const at of [2, 64 + 2]) worker.letters[at] = 1000;
    worker.deliver();
    while (pool.completed(true).length === 0);
  });
  try {
    app.step(1 / 60);
    garble = true;
    expect(() => app.step(1 / 60)).toThrow("No System at 1000");
    garble = false;
    app.step(1 / 60);
    expect(counts(app)).toMatchObject({ few: all(2, 512), many: all(2, 256) });
  } finally {
    await app.dispose();
  }
});

test.each([
  ["as fast as it can", 0],
  ["60 times a second", 16],
])(
  "timers go on firing on a Task Pool Worker of an App that steps %s",
  {
    timeout: 20_000,
  },
  async (_, pause) => {
    const app = await start(nodeHost(), (pool, few, many) => {
      many.run();
      const slices = few.start();
      for (let i = 0; i < slices; i++) pool.submit(few, i, i + 1);
      while (pool.completed(true).length === 0);
      few.finish();
    });
    try {
      const until = Date.now() + 1000;
      while (Date.now() < until) {
        app.step(1 / 60);
        if (pause) await new Promise((resolve) => setTimeout(resolve, pause));
      }
      // A timer of 1 ms each time.
      expect(counts(app).timers).toBeGreaterThan(100);
    } finally {
      await app.dispose();
    }
  },
);

test("hundreds of letters and messages in turn each run once", { timeout: 20_000 }, async () => {
  const app = await start(nodeHost(), inTurn);
  try {
    for (let i = 0; i < 400; i++) app.step(1 / 60);
    expect(counts(app)).toMatchObject({ few: all(400, 512), many: all(400, 256) });
  } finally {
    await app.dispose();
  }
});
