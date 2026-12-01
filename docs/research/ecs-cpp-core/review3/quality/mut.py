import subprocess,sys,os
R='/home/loki/.cache/icicle-ecs/review3/quality/m/'
C='packages/core/native/ecs.cpp';W='packages/core/src/world.ts';K='packages/core/src/kernels.ts';T='packages/core/src/transform.ts';CM='packages/core/src/commands.ts'; TP='packages/core/src/task-pool.ts'; TW='packages/core/src/task-worker.ts'
M=[
('spawn>30 not SLOW',C,'if (n > LIST_MAX) return SLOW;',''),
('learnList 31 steps overflow not marked',C,'if (list.steps == 31) { list.plain = 0; break; }','if (list.steps == 31) { break; }'),
('learnList duplicate not marked',C,'list.plain = 0;\n    else given','list.plain = 1;\n    else given'),
('transition evict slot wrong (always same probe)',C,'if (t->from == from + 1 && t->key == key) return t;','if (t->from == from + 1) return t;'),
('transition no probe limit: key evict never',C,'if (i == 0 || !t->from) h.argument = addressOf(t);','h.argument = addressOf(t);'),
('list hash hit w/o compare of ids',C,'if (list.ids[i] != *value) return false;','if ((list.ids[i]&~HAS) != (*value&~HAS)) return false;'),
('generation retire in C++',C,'if (at.generation < 1u << 21) h.free','if (at.generation < 1u << 22) h.free'),
('own-page chunk base',C,'h.chunks[h.chunkCount].base = got;','h.chunks[h.chunkCount].base = got + 64;'),
('ring full check C++',C,'h.freeTail - h.freeHead > h.freeMask','h.freeTail - h.freeHead > h.freeMask + 1'),
('NEED_LOCATION',C,'if (!reuse && !h.locations[index >> h.shift]) return h.argument = index, NEED_LOCATION;','if (!reuse && !h.locations[index >> h.shift]) return h.argument = index - 1, NEED_LOCATION;'),
('realBase not applied',C,'h.realBase = h.realCount;','h.realBase = 0;'),
('partial Command at run end',C,'if (end - pos < 2 || c[1] > end - pos) return DONE;','if (end - pos < 2) return DONE;'),
('run size one Command',W,'Math.max(RUN, least)','RUN'),
('code copy regrow',W,'Math.min(used - from, code[0].length)','Math.min(used - from, RUN)'),
('reals growth',W,'if (reals[0].length < spawned * 2) {','if (reals[0].length < 64) {'),
('place > one scratch of pieces',T,'at < slices.length; at += room','at < Math.min(room, slices.length); at += room'),
('place to==next batch offset',T,'const slice = slices[at + i] as Slice;','const slice = slices[i] as Slice;'),
('placed stamp',T,'if (scratch[PLACED]) world.stamps(GlobalTransform).count++;',''),
('4GiB limit',W,'if (end >= 2 ** 32)','if (end >= 2 ** 53)'),
('insert first-moves order',W,'if (change.to !== from) row = move(e, row, change);\n      if (moves) detach(e, list);','if (moves) detach(e, list);\n      if (change.to !== from) row = move(e, row, change);'),
('attached grows guard',W,'if (attached) throw new Error("Only the thread that made a World makes it larger.");',''),
('spawnLists cap',W,'if (spawnListCount > 4096)','if (spawnListCount > 4096000)'),
('KEPT',CM,'if (this.words.u32.length > KEPT) this.words = noWords;',''),
('observe set mid replay',W,'const status = world.observe ? SLOW : kernels.replay','const status = kernels.replay'),
('replay SLOW archetype to',C,'if (h.archetypes[id].slow) return SLOW;',''),
('despawn w/ children fast',C,'op == DESPAWN && at.first','op == DESPAWN && 0'),
('stamp not bumped',C,'c.stamp = ++h.stamps','c.stamp = h.stamps'),
('sparePrev unlink',C,'if (a.spareNext) h.archetypes[a.spareNext - 1].sparePrev = a.sparePrev;',''),
('childOf orphan check generation',C,'parent.generation == parents[i * 2 + 1] && of.global','of.global'),
('LISTS drift 4096',C,'LISTS = 1024','LISTS = 4096'),
('TRANSITIONS drift',C,'TRANSITIONS = 4096','TRANSITIONS = 8192'),
('TRANS const TS drift',W,'wordsFor(4096 * 8)','wordsFor(1024 * 8)'),
('wordsTo memory.grow(0)',W,'if (end > memory.buffer.byteLength) memory.grow(0);',''),
('sideband Recorded over pool',TP,'if (value instanceof Recorded) {','if (false as boolean && value instanceof Recorded) {'),
('tail alignment',TW,'let at = RESULT_HEADER_BYTES + Math.ceil(bytes.length / 4) * 4;','let at = RESULT_HEADER_BYTES + Math.ceil(bytes.length / 4) * 4 + 0*1;'),
('letter too long',TP,'LISTS + runs.length + ends.length * 2 <= LETTER','true'),
('w.sent reset on fail',TP,'        w.sent = undefined;\n',''),
('index >= realCount',C,'if (index >= h.realCount) return SLOW;',''),
]
only=sys.argv[1:] 
for n,(name,f,a,b) in enumerate(M):
    if only and str(n) not in only: continue
    p=R+f; s=open(p).read()
    if s.count(a)!=1: print(n,name,'NOMATCH',s.count(a)); continue
    open(p,'w').write(s.replace(a,b))
    w=open(R+'packages/core/src/ecs-wasm.ts').read()
    try:
        if f==C:
            r=subprocess.run(['bash','packages/core/scripts/build-wasm.sh'],cwd=R,capture_output=True,text=True,env={**os.environ,'WASI_SDK':'/home/loki/.cache/icicle-shots/toolchains/text-wasm/build-wasm/wasi-sdk-34.0-x86_64-linux'})
            if r.returncode: print(n,name,'BUILDFAIL',r.stderr[-300:]); continue
        try:
            for sel in ('packages/core/src/ecs packages/core/src/commands.test.ts packages/core/src/world packages/core/src/transform packages/core/src/query packages/core/src/message test/ecs','packages/core packages/host-node/src/letters packages/host-node/src/parallel test/ecs'):
                r=subprocess.run('timeout 120 pnpm vitest run --project unit '+sel+' 2>&1 | grep -aE "FAIL|Tests|Error:" | head -6',shell=True,cwd=R,capture_output=True,text=True)
                o=r.stdout
                if 'FAIL' in o or 'failed' in o or 'Tests' not in o: break
        except Exception as e: o=str(e)
        print(n,name,'KILLED' if 'FAIL' in o or 'failed' in o or 'Tests' not in o else 'SURVIVED',o.replace('\n',' | ')[-160:],flush=True)
    finally:
        open(p,'w').write(s); open(R+'packages/core/src/ecs-wasm.ts','w').write(w)
