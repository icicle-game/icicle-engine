import subprocess,sys
C='packages/core/native/ecs.cpp';W='packages/core/src/world.ts'
muts=[(C,' || !a.childOf != !h.archetypes[id].childOf',''),
(C,'if (t->tells && h.eventCount == h.eventRoom) return EVENTS;',''),
(C,'if (t->tells) tell(h, from + 1, id + 1, index, generation);',''),
(C,'if (t->tells) tell(h, from + 1, id + 1','if (t->tells) tell(h, id + 1, from + 1'),
(W,'      st[H.eventRoom] = 0;\n',''),
(W,'st[H.eventRoom] = room - 1',''),
(W,'spare.push([code, reals]);','[code, reals] = outer;'),
(W,'      st[H.reals] = reals[1];\n      st[H.realCount] = realCount;','      st[H.realCount] = realCount;'),
(W,'i.c.object || i.c === ChildOf ? HAS','i.c.object ? HAS'),
]
for p,a,b in muts[1:2]+muts[4:6]:
    t=open(p).read(); assert t.count(a)==1,(a,t.count(a))
    open(p,'w').write(t.replace(a,b))
    r=subprocess.run('bash packages/core/scripts/build-wasm.sh',shell=True,capture_output=True,text=True) if p==C else None
    if r and r.returncode: print('NOBUILD',a[:60],r.stderr[:200])
    r=subprocess.run('timeout 120 setsid -w node_modules/.bin/vitest run packages/core/src/ecs-core.test.ts packages/core/src/ecs-random.test.ts --project unit',shell=True,capture_output=True,text=True)
    import re
    print(r.returncode,a[:60].replace('\n',' '),re.findall(r'FAIL .*',r.stdout)[:3],flush=True)
    subprocess.run('git checkout -q packages',shell=True)
