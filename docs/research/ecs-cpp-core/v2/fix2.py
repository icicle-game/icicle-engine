import re
p='packages/core/src/task-worker.ts'; t=open(p).read()
def sub(a,b,n=1):
    global t
    assert t.count(a)==n,(a,t.count(a)); t=t.replace(a,b)
sub('''  /** Where a message has it go on, once the thread did what else there was. */
  readonly rest: MessagePort;
''','''  /** Has it go on once the thread did what else there was. */
  readonly rest: () => void;
  /** It rests, so `rest` is not for now. */
  resting: boolean;
''')
sub('''        s.scheduleNames[m.scheduleNumber] = m.schedule;
        if (m.layout) s.layout = m.layout;
        s.ran = (s.ran + 1) | 0;
        run(s, m);
      }''','''        // It may have rested with a letter unread that was given before this.
        while (s.ran !== m.task && !s.dead) runLetter(s);
        s.scheduleNames[m.scheduleNumber] = m.schedule;
        if (m.layout) s.layout = m.layout;
        s.ran = (s.ran + 1) | 0;
        run(s, m.lane, () => m);
      }''')
sub('''  for (let stay = true; stay; ) {
''','''  for (let stay = true; stay && !s.dead; ) {
''')
sub('''    for (let tasks = 0; ; ) {
''','''    for (let tasks = 0; !s.dead; ) {
''')
sub('''        const letter = s.letters[s.ran & (LANES - 1)] as Float64Array;
        if (letter[KIND] === IN_MESSAGE) break;
        rests = tasks === LONG_STINT;
        if (rests) break;
        tasks++;
        s.ran = (s.ran + 1) | 0;
        run(s, opened(s, letter));
        continue;''','''        if (nextLetter(s)[KIND] === IN_MESSAGE) break;
        rests = tasks === LONG_STINT;
        if (rests) break;
        tasks++;
        runLetter(s);
        continue;''')
sub('''      s.rest.postMessage(0);
      return;''','''      if (!s.resting) s.rest();
      s.resting = true;
      return;''')
sub('''    stay = given !== s.ran && s.letters[s.ran & (LANES - 1)]?.[KIND] === IN_LETTER;
  }
}
''','''    stay = given !== s.ran && nextLetter(s)[KIND] === IN_LETTER;
  }
}

const nextLetter = (s: Served) => s.letters[s.ran & (LANES - 1)] as Float64Array;

/** Runs the task in the next letter. */
function runLetter(s: Served): void {
  const letter = nextLetter(s);
  s.ran = (s.ran + 1) | 0;
  run(s, letter[LANE] as number, () => opened(s, letter));
}
''')
sub('): Omit<RunMessage, "scheduleNumber"> {','): TaskOrder {')
sub('''/** The task in a letter. */''','''type TaskOrder = Omit<RunMessage, "scheduleNumber" | "task">;

/** The task in a letter. */''')
sub('''  const { port1: rest, port2: rested } = new MessageChannel();
  const s: Served = {''','''  const rested = () => {
    s.resting = false;
    if (!s.dead) serveLetters(s);
  };
  // Node takes very many messages before it does anything else, such as firing a timer.
  const { setImmediate } = globalThis as { setImmediate?: (f: () => void) => void };
  let rest = () => setImmediate?.(rested);
  if (!setImmediate) {
    const { port1, port2 } = new MessageChannel();
    port2.onmessage = rested;
    rest = () => port1.postMessage(0);
  }
  const s: Served = {''')
sub('''    rest,
  };
  rested.onmessage = () => {
    if (!s.dead) serveLetters(s);
  };
''','''    rest,
    resting: false,
  };
''')
sub('''function run(s: Served, m: Omit<RunMessage, "scheduleNumber">): void {''','''/** Runs the task that `order` gives, and writes the result to the lane. */
function run(s: Served, lane: number, order: () => TaskOrder): void {''')
sub('''  try {
    if (m.pages)''','''  try {
    const m = order();
    if (m.pages)''')
sub('s.results[m.lane]','s.results[lane]',2)
open(p,'w').write(t)
p='packages/core/src/task-pool.ts'; t=open(p).read()
sub('''  /** What letters call the Schedule. */
  readonly scheduleNumber: number;
''','''  /** What letters call the Schedule. */
  readonly scheduleNumber: number;
  /** How many tasks it was given before. */
  readonly task: number;
''')
sub('''        scheduleNumber: number,
''','''        scheduleNumber: number,
        task: given,
''')
open(p,'w').write(t)
p='packages/host-node/src/letters.test.ts'; t=open(p).read()
sub('new Int32Array(2),','new Int32Array(new SharedArrayBuffer(8)),'); sub('new Float64Array(0),','new Float64Array(new SharedArrayBuffer(0)),')
open(p,'w').write(t)
