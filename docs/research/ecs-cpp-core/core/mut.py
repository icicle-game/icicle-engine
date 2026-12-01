import subprocess,sys
C='packages/core/native/ecs.cpp';W='packages/core/src/world.ts'
muts=[(C,'a.childOf && stride && a.columns','a.childOf && a.columns'),
(C,'if (t->slow) return SLOW;',''),
(C,'if (a.tracked && h.eventCount == h.eventRoom) return EVENTS;\n      if (a.childOf)','if (a.childOf)'),
(C,'if (a.tracked && h.eventCount == h.eventRoom) return EVENTS;\n      const Ends','const Ends'),
(C,'of.generation != parent[1] || of.archetype == NONE) return SLOW','(of.archetype == 12345678)) return SLOW'),
(C,'if (parent[0] >= h.indices) return SLOW;','' ),
(C,'*ends.last = at.prev;',';'),(C,'*ends.first = at.next;',';'),
(C,'tell(h, from * 2 + 1','tell(h, from * 2'),
(C,'+ 3 : 0;','+ 3 : list.parent;'),
(W,'for (const m of told) messages.makeRoom(m, EVENT_ROOM);',''),
(W,'if (status === EVENTS) continue;',''),
(W,'if ((st[H.eventCount] as number) > 0) tellAll();',''),
]
for p,a,b in muts:
    t=open(p).read(); assert t.count(a)==1,(a,t.count(a))
    open(p,'w').write(t.replace(a,b))
    r=subprocess.run('bash packages/core/scripts/build-wasm.sh',shell=True,capture_output=True,text=True) if p==C else None
    if r and r.returncode: print('NOBUILD',a[:60],r.stderr[:200])
    r=subprocess.run('timeout 120 setsid -w node_modules/.bin/vitest run packages/core/src/ecs-core.test.ts packages/core/src/ecs-random.test.ts --project unit',shell=True,capture_output=True,text=True)
    import re
    print(r.returncode,a[:60].replace('\n',' '),re.findall(r'FAIL .*',r.stdout)[:3],flush=True)
    subprocess.run('git checkout -q packages',shell=True)
