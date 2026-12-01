import os
B=os.path.expanduser("~/Workspace/icicle-game/icicle-wasm-ecs/packages/core/src/")
def load(f): return open(B+f).read()
def save(f,s): open(B+f,"w").write(s)
def rep(s,a,b):
    assert s.count(a)==1,(s.count(a),a[:90]); return s.replace(a,b)
s=load("task-pool.ts")
s=rep(s,'''  readonly results: readonly SharedArrayBuffer[];
  readonly thread?: Optional<number>;
}
''','''  readonly results: readonly SharedArrayBuffer[];
  readonly thread?: Optional<number>;
  /** Where tasks are written that need no message of their own. */
  readonly mail: SharedArrayBuffer;
}

/**
 * A Worker that has run a task waits a while for the next here, as a message costs far more. Two
 * Int32, how many tasks it was given and whether it waits, then a letter for each task it can hold:
 * Float64, LETTER of them.
 */
export const GIVEN = 0;
export const WAITS = 1;
export const LETTER = 64;
export const MAIL_HEADER_BYTES = 8;
/** A task's letter holds these, then each Query's previous run, NaN for none, then each window's two ends. */
export const KIND = 0;
export const SCHEDULE = 1;
export const POSITION = 2;
export const TICK = 3;
export const FROM = 4;
export const TO = 5;
export const LANE = 6;
/** 1 when the layout it was last sent is another by now. */
export const RELAID = 7;
export const LISTS = 8;
/** What a letter's KIND says: the task is in a message, or in the letter. */
export const IN_MESSAGE = 0;
export const IN_LETTER = 1;
/** How often a thread looks before it waits asleep, which takes longer to end. */
export const SPINS = 20_000;
''')
s=rep(s,'''  /** The result buffer to write to. */
  readonly lane: number;
}
''','''  /** The result buffer to write to. */
  readonly lane: number;
  /** What letters call the Schedule. */
  readonly scheduleNumber: number;
}

/** Tells a Worker that there is a letter. */
export interface WakeMessage {
  readonly type: "wake";
}
''')
s=rep(s,"const LANES = 2;","export const LANES = 2;")
s=rep(s,'''    const death = new SharedArrayBuffer(4 + DEATH_BYTES);
    const worker =''','''    const death = new SharedArrayBuffer(4 + DEATH_BYTES);
    const mail = new SharedArrayBuffer(MAIL_HEADER_BYTES + LANES * LETTER * 8);
    const worker =''')
s=rep(s,'''      thread: init.threads?.[i],
    };''','''      thread: init.threads?.[i],
      mail,
    };''')
s=rep(s,'''    const fixed = { worker, n: i + 1, lanes, death: new Int32Array(death), ready };''','''    const fixed = {
      worker,
      n: i + 1,
      lanes,
      death: new Int32Array(death),
      ready,
      mail: new Int32Array(mail, 0, 2),
      letters: Array.from(
        { length: LANES },
        (_, k) => new Float64Array(mail, MAIL_HEADER_BYTES + k * LETTER * 8, LETTER),
      ),
      /** The Schedules whose numbers it knows. */
      schedules: new Set<string>(),
    };''')
s=rep(s,"    return { ...fixed, pages: 0, structure: -1, out };","    const sent = undefined as Optional<Float64Array>;\n    return { ...fixed, pages: 0, structure: -1, sent, out };")
a=s.index("    const message: RunMessage = {\n      type: \"run\","); b=s.index("  const decode = (task: Task")
s=s[:a]+'''    const free = w.lanes.findIndex((l) => !w.out.some((o) => o.lane === l));
    const lane = w.lanes[free] as Slot["lanes"][number];
    const { params } = task;
    const lastRuns = params.lastRuns();
    const windows = params.windows();
    let number = scheduleNumbers.get(task.schedule);
    if (number === undefined) {
      number = scheduleNumbers.size;
      scheduleNumbers.set(task.schedule, number);
    }
    const given = w.mail[GIVEN] as number;
    const letter = w.letters[given & (LANES - 1)] as Float64Array;
    const relaid = fresh && layout;
    const runs = Object.values(lastRuns);
    const ends = Object.values(windows);
    const lettered =
      pages.length === 0 &&
      w.schedules.has(task.schedule) &&
      !(relaid && w.sent !== relaid.words) &&
      LISTS + runs.length + ends.length * 2 <= LETTER;
    letter[KIND] = lettered ? IN_LETTER : IN_MESSAGE;
    if (lettered) {
      letter[SCHEDULE] = number;
      letter[POSITION] = task.position;
      letter[TICK] = task.tick;
      letter[FROM] = task.from;
      letter[TO] = task.to;
      letter[LANE] = free;
      letter[RELAID] = relaid ? 1 : 0;
      let at = LISTS;
      for (const run of runs) letter[at++] = run ?? NaN;
      for (const [from, to] of ends) {
        letter[at++] = from;
        letter[at++] = to;
      }
    }
    w.pages += pages.length;
    w.structure = structure;
    w.out.push({ task, lane });
    Atomics.store(lane.head, 0, 0);
    Atomics.store(w.mail, GIVEN, (given + 1) | 0);
    if (!lettered) {
      w.schedules.add(task.schedule);
      if (relaid) w.sent = relaid.words;
      const message: RunMessage = {
        type: "run",
        ...(pages.length > 0 && { pages }),
        ...(relaid && { layout: relaid.words }),
        schedule: task.schedule,
        position: task.position,
        tick: task.tick,
        lastRuns,
        windows,
        from: task.from,
        to: task.to,
        lane: free,
        scheduleNumber: number,
      };
      w.worker.postMessage(message);
    }
    // It looks once more after it said that it waits no longer.
    if (Atomics.load(w.mail, WAITS) === 1) Atomics.notify(w.mail, GIVEN);
    else if (lettered) w.worker.postMessage({ type: "wake" } satisfies WakeMessage);
    return true;
  };

'''+s[b:]
s=rep(s,"  const queue: Task[] = [];\n","  const queue: Task[] = [];\n  /** What letters call the Schedules. */\n  const scheduleNumbers = new Map<string, number>();\n")
s=rep(s,'''        if (harvest() || failure || !wait || !workers.some((w) => w.out.length > 0)) break;
        Atomics.wait(control, 0, seen);''','''        if (harvest() || failure || !wait || !workers.some((w) => w.out.length > 0)) break;
        let spins = 0;
        while (spins < SPINS && Atomics.load(control, 0) === seen) spins++;
        if (spins === SPINS) Atomics.wait(control, 0, seen);''')
save("task-pool.ts",s)
s=load("task-worker.ts")
s=rep(s,'''  readonly death: SharedArrayBuffer;
  /** Set once''','''  readonly death: SharedArrayBuffer;
  readonly mail: Int32Array;
  readonly letters: readonly Float64Array[];
  /** How many tasks it has run. */
  ran: number;
  /** The Schedules by what letters call them, and the layout it was last sent. */
  readonly scheduleNames: string[];
  layout: Optional<Float64Array>;
  /** Set once''')
s=rep(s,"const m = message as InitMessage | RunMessage;","const m = message as InitMessage | RunMessage | WakeMessage;")
s=rep(s,"    } else run(served as Served, m);\n",'''    } else {
      const s = served as Served;
      if (m.type === "run") {
        s.scheduleNames[m.scheduleNumber] = m.schedule;
        if (m.layout) s.layout = m.layout;
        s.ran = (s.ran + 1) | 0;
        run(s, m);
      }
      serveLetters(s);
    }
''')
s=rep(s,"async function rebuild(",'''/** How long it waits for a letter asleep, and until it lets the thread do what else there is, in milliseconds. */
const NAP = 50;
const STINT = 250;

/** Runs the tasks in letters, until none came for a while or the next is in a message. */
function serveLetters(s: Served): void {
  const { mail } = s;
  const until = Date.now() + STINT;
  for (let stay = true; stay; ) {
    Atomics.store(mail, WAITS, 1);
    for (;;) {
      const given = Atomics.load(mail, GIVEN);
      if (given !== s.ran) {
        const letter = s.letters[s.ran & (LANES - 1)] as Float64Array;
        if (letter[KIND] === IN_MESSAGE) break;
        s.ran = (s.ran + 1) | 0;
        run(s, opened(s, letter));
        continue;
      }
      if (Date.now() > until) break;
      let spins = 0;
      while (spins < SPINS && Atomics.load(mail, GIVEN) === given) spins++;
      if (spins === SPINS && Atomics.wait(mail, GIVEN, given, NAP) === "timed-out") break;
    }
    Atomics.store(mail, WAITS, 0);
    // One may have been given meanwhile, by a thread that took this one to wait still.
    const given = Atomics.load(mail, GIVEN);
    stay = given !== s.ran && s.letters[s.ran & (LANES - 1)]?.[KIND] === IN_LETTER;
  }
}

/** The task in a letter. */
function opened(s: Served, letter: Float64Array): Omit<RunMessage, "scheduleNumber"> {
  const schedule = s.scheduleNames[letter[SCHEDULE] as number] as string;
  const position = letter[POSITION] as number;
  const params = boundFor(s, schedule, position).params;
  let at = LISTS;
  const lastRuns: Record<string, Optional<number>> = {};
  for (const name of params.queryNames) {
    const run = letter[at++] as number;
    lastRuns[name] = Number.isNaN(run) ? undefined : run;
  }
  const windows: Record<string, Window> = {};
  for (const name of params.readerNames) {
    windows[name] = [letter[at++] as number, letter[at++] as number];
  }
  return {
    type: "run",
    ...(letter[RELAID] === 1 && s.layout && { layout: s.layout }),
    schedule,
    position,
    tick: letter[TICK] as number,
    lastRuns,
    windows,
    from: letter[FROM] as number,
    to: letter[TO] as number,
    lane: letter[LANE] as number,
  };
}

function boundFor(
  s: Served,
  schedule: string,
  position: number,
): { system: System; params: BoundParams; written: [string, unknown][] } {
  const key = `${schedule}#${position}`;
  let bound = s.bound.get(key);
  if (!bound) {
    const system = s.schedules.find((f) => f.id === schedule)?.systems[position]?.entry.value;
    if (!system) throw new Error(`No System at ${position} in Schedule "${schedule}".`);
    const written: [string, unknown][] = [];
    const sink = {
      write: (msg: { id: string }, value: unknown) =>
        written.push([msg.id, { ...(value as object) }]),
    };
    bound = { system, params: bindParams(system, s.world, sink), written };
    s.bound.set(key, bound);
  }
  return bound;
}

async function rebuild(''')
a=s.index("    const system = s.schedules.find((f) => f.id === m.schedule)?"); b=s.index("    const slices = params.resume(m.lastRuns, m.windows);")
s=s[:a]+"    const { system, params, written } = boundFor(s, m.schedule, m.position);\n"+s[b:]
s=rep(s,"readonly bound: Map<string, { params: BoundParams; written: [string, unknown][] }>;","readonly bound: Map<\n    string,\n    { system: System; params: BoundParams; written: [string, unknown][] }\n  >;")
s=rep(s,"function run(s: Served, m: RunMessage): void {",'function run(s: Served, m: Omit<RunMessage, "scheduleNumber">): void {')
s=rep(s,"    death: init.death,\n  };","    death: init.death,\n    mail: new Int32Array(init.mail, 0, 2),\n    letters: Array.from(\n      { length: LANES },\n      (_, k) => new Float64Array(init.mail, MAIL_HEADER_BYTES + k * LETTER * 8, LETTER),\n    ),\n    ran: 0,\n    scheduleNames: [],\n    layout: undefined,\n  };")
s=rep(s,"  FAILED,\n","  FAILED,\n  FROM,\n  GIVEN,\n  IN_LETTER,\n  IN_MESSAGE,\n")
s=rep(s,"  type InitMessage,\n","  type InitMessage,\n  KIND,\n  LANE,\n  LANES,\n  LETTER,\n  LISTS,\n  MAIL_HEADER_BYTES,\n")
s=rep(s,"  OK,\n","  OK,\n  POSITION,\n  RELAID,\n")
s=rep(s,"  type SliceResult,\n  taskWorkerDied,\n","  SCHEDULE,\n  type SliceResult,\n  SPINS,\n  taskWorkerDied,\n  TICK,\n  TO,\n  WAITS,\n  type WakeMessage,\n")
s=rep(s,"import { type BoundParams, bindParams, type LogRecords } from","import { type BoundParams, bindParams, type LogRecords, type System, type Window } from")
save("task-worker.ts",s)
s=load("system.ts")
s=rep(s,"  /** The Message readers, by parameter name, iterated since","  /** The names that `lastRuns` and `windows` give, in their order. */\n  readonly queryNames: readonly string[];\n  readonly readerNames: readonly string[];\n  /** The Message readers, by parameter name, iterated since")
s=rep(s,"    iterated: () =>","    queryNames: queries.map(([name]) => name),\n    readerNames: [...readers.keys()],\n    iterated: () =>")
save("system.ts",s)
c=load("commands.ts")
c=rep(c,'''  private readonly known = new Map<AnyComponent, Optional<Encoder>>();
''','''  private readonly known = new Map<AnyComponent, Optional<Encoder>>();
  /** The Components last spawned with, by place in the list, as the next is often alike. */
  private readonly lastListed: AnyComponent[] = [];
  private readonly lastEncoders: Optional<Encoder>[] = [];
''')
c=rep(c,'''  private value(at: number, c: AnyComponent, value: unknown): number {
    const encoder = this.encoder(c);
''','''  private value(at: number, c: AnyComponent, value: unknown, encoder: Optional<Encoder>): number {
''')
c=rep(c,'''      at = this.value(at, pair[0], pair[1]);
''','''      if (this.lastListed[i] !== pair[0]) {
        this.lastListed[i] = pair[0];
        this.lastEncoders[i] = this.encoder(pair[0]);
      }
      at = this.value(at, pair[0], pair[1], this.lastEncoders[i]);
''')
c=rep(c,"this.value(this.used + 4, pair[0], pair[1]) : 0;","this.value(this.used + 4, pair[0], pair[1], this.encoder(pair[0])) : 0;")
c=c.replace("private value(at: number, c: AnyComponent, value: unknown, encoder","private value(at: number, value: unknown, encoder").replace("this.value(at, pair[0], pair[1], this.last","this.value(at, pair[1], this.last").replace("this.value(this.used + 4, pair[0], pair[1], this","this.value(this.used + 4, pair[1], this")
save("commands.ts",c)
