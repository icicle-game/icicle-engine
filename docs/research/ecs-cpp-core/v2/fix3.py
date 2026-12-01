t=''
def sub(a,b,n=1):
    global t
    assert t.count(a)==n,(a,t.count(a)); t=t.replace(a,b)
p='packages/core/native/ecs.cpp'; t=open(p).read()
sub("} else if (!fits && size.spares)","} else if (size.spares && (!fits || h.chunkCount == h.chunkLimit))")
open(p,'w').write(t)
p='packages/core/src/world.ts'; t=open(p).read()
sub('''    const bytes = roundUp(16, end);
    const archetype = new''','''    const bytes = roundUp(16, end);
    // First, as there may be no room for it.
    const [own, address] =
      tables && !attached ? wordsFor(sorted.length * 2 + entries.length) : [noWords, 0];
    const archetype = new''')
sub('''      const [own, address] = wordsFor(sorted.length * 2 + entries.length);
''','')
sub('''  const detach = (e: Entity): void => {
    const list = listOf(e);
    if''','''  const detach = (e: Entity, list = listOf(e)): void => {
    if''')
sub('''        detach(e);
      }
      let row = locate(e);
      const [from] = row;
      const change = inserting(from, c);
      if (change.to !== from) row = move(e, row, change);
''','''      }
      let row = locate(e);
      const [from] = row;
      const list = moves ? listOf(e) : undefined;
      const change = inserting(from, c);
      // First, as there may be no room for it.
      if (change.to !== from) row = move(e, row, change);
      if (moves) detach(e, list);
''')
sub('''      if (c === ChildOf) detach(e);
      if (c === SceneId) rename(e, read(row, SceneId) as Optional<string>, undefined);
      move(e, row, removing(archetype, c));
''','''      const list = c === ChildOf ? listOf(e) : undefined;
      const name = c === SceneId ? (read(row, SceneId) as Optional<string>) : undefined;
      // First, as there may be no room for it.
      move(e, row, removing(archetype, c));
      if (c === ChildOf) detach(e, list);
      if (c === SceneId) rename(e, name, undefined);
''')
sub('''      detach(e);
      if (!hasChildren(e)) return destroy(e);
      // Breadth first: the Entity, its children, then theirs.
      const doomed = [e];
      for (let i = 0; i < doomed.length; i++) doomed.push(...children(doomed[i] as Entity));
''','''      if (!hasChildren(e)) {
        roomForFree(1);
        detach(e);
        return destroy(e);
      }
      // Breadth first: the Entity, its children, then theirs.
      const doomed = [e];
      for (let i = 0; i < doomed.length; i++) doomed.push(...children(doomed[i] as Entity));
      roomForFree(doomed.length);
      detach(e);
''')
sub('''  /** Frees one Entity's row and index, leaving its children alone. */''','''  /** Frees one Entity's row and index, which there is room to keep, leaving its children alone. */''')
sub('''      roomForFree(1);
      const tail''','''      const tail''')
sub('''  let free: Uint32Array = new Uint32Array();''','''  let free: Uint32Array = noWords;''')
open(p,'w').write(t)
p='packages/core/src/commands.ts'; t=open(p).read()
sub('''  /** Memory for a value whose fields' writers need more than the alignment of a word. */
  readonly aligned: Optional<Words>;''','''  /** Whether its fields' writers need more than the alignment of a word. */
  readonly aligned: boolean;''')
sub('''      aligned: fields.some((f) => f.floats === 0 && !f.entity && f.field.align > 4)
        ? wordsOf(info.stride)
        : undefined,
''','''      aligned: fields.some((f) => f.floats === 0 && !f.entity && f.field.align > 4),
''')
sub('''  const { stride, fields, aligned } = encoder;
  if (aligned && words !== aligned) {
    const temporaries = encode(aligned, 0, value, encoder);
    words.u32.set(aligned.u32, base);
    return temporaries;
  }''','''  const { stride, fields, aligned } = encoder;
  if (aligned && base !== 0) {
    const own = wordsOf(stride);
    const temporaries = encode(own, 0, value, encoder);
    words.u32.set(own.u32, base);
    return temporaries;
  }''')
sub('''  private readonly lastListed: AnyComponent[] = [];
  private readonly lastEncoders: Optional<Encoder>[] = [];
''','''  private lastListed: AnyComponent[] = [];
  private lastEncoders: Optional<Encoder>[] = [];
  /** Whether a value is being recorded, and the Commands that its getters recorded. */
  private busy = false;
  private before: Uint32Array[] = [];
''')
sub('''  private record(record: CommandRecord): void {''','''  /** Has a Command that a value's getter records come before the one with that value. */
  private nested<T>(record: () => T): T {
    const { words, used, temporaries, lastListed, lastEncoders, before } = this;
    this.words = noWords;
    this.used = 0;
    this.lastListed = [];
    this.lastEncoders = [];
    this.before = [];
    this.busy = false;
    try {
      return record();
    } finally {
      if (this.used > 0) before.push(this.words.u32.subarray(0, this.used));
      Object.assign(this, { words, used, temporaries, lastListed, lastEncoders, before });
      this.busy = true;
    }
  }
  /** Puts them before the words from `used` to `end`; how many words they are. */
  private putBefore(end: number): number {
    const { before } = this;
    this.before = [];
    const n = before.reduce((n, b) => n + b.length, 0);
    this.room(end + n);
    const { u32 } = this.words;
    u32.copyWithin(this.used + n, this.used, end);
    for (const b of before) {
      u32.set(b, this.used);
      this.used += b.length;
    }
    return n;
  }
  private record(record: CommandRecord): void {''')
a=t.index("  readonly spawn = (...inits"); b=t.index("  readonly remove = (e: Entity, c")
t=t[:a]+'''  readonly spawn = (...inits: never[]): Entity => {
    if (this.busy) return this.nested(() => this.spawn(...inits));
    const pairs = inits as unknown as Pair[];
    const { lastListed, lastEncoders } = this;
    for (let i = 0; i < pairs.length; i++) {
      const [c] = pairs[i] as Pair;
      if (lastListed[i] !== c) {
        lastListed[i] = c;
        lastEncoders[i] = this.encoder(c);
      }
      if (!lastEncoders[i]) {
        this.record(["spawn", pairs.map((p) => this.own(p))]);
        this.spawned++;
        return -++this.since;
      }
    }
    let at = this.used + 2;
    this.temporaries = false;
    this.busy = true;
    try {
      for (let i = 0; i < pairs.length; i++)
        at = this.value(at, (pairs[i] as Pair)[1], lastEncoders[i] as Encoder);
    } catch (error) {
      this.busy = false;
      if (this.before.length > 0) this.putBefore(this.used);
      throw error;
    }
    this.busy = false;
    if (this.before.length > 0) at += this.putBefore(at);
    this.room(at);
    const { u32 } = this.words;
    u32[this.used] = SPAWN + (this.temporaries ? TEMPORARIES : 0) + pairs.length * 256;
    u32[this.used + 1] = at - this.used;
    this.used = at;
    this.spawned++;
    return -++this.since;
  };
  readonly insert = (e: Entity, ...init: never[]): void => {
    if (this.busy) return this.nested(() => this.insert(e, ...init));
    const pair = init as unknown as Pair;
    const encoder = this.encoder(pair[0]);
    if (!encoder || !this.aims(e)) {
      this.record(["insert", e, this.own(pair)]);
      return;
    }
    this.temporaries = false;
    this.busy = true;
    let end: number;
    try {
      end = this.value(this.used + 4, pair[1], encoder);
    } catch (error) {
      this.busy = false;
      if (this.before.length > 0) this.putBefore(this.used);
      throw error;
    }
    this.busy = false;
    if (this.before.length > 0) end += this.putBefore(end);
    this.head(INSERT + (this.temporaries ? TEMPORARIES : 0), e, end - this.used);
    this.used = end;
  };
'''+t[b:]
sub('''  readonly remove = (e: Entity, c: AnyComponent): void => {
''','''  readonly remove = (e: Entity, c: AnyComponent): void => {
    if (this.busy) return this.nested(() => this.remove(e, c));
''')
sub('''  readonly despawn = (e: Entity): void => {
''','''  readonly despawn = (e: Entity): void => {
    if (this.busy) return this.nested(() => this.despawn(e));
''')
open(p,'w').write(t)
