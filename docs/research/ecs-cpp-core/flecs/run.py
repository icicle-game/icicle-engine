import os, statistics, subprocess, sys, json, time
H=os.path.expanduser("~/.cache/icicle-flecs/"); ROOT=H+"engine"
env0={**os.environ,"TMPDIR":os.path.expanduser("~/.cache/icicle-tmp")}
ROUNDS=int(sys.argv[1]); FILTER=sys.argv[2:]
TREE=[(v,t) for v in("C","P","Cr","Pr") for t in (1,)]+[("Pd",14),("Cr",14),("Pr",14),("Pd",8)]
def flecs(v): return [(v,1),(v,8),(v,14)]
L={
 "flat:1000":flecs("-"),"flat:10000":flecs("-"),"flat:100000":flecs("-"),
 "arch:300:1":flecs("-"),"arch:300:4":flecs("-"),"arch:1200:1":flecs("-"),"arch:40:256":flecs("-"),
 "tree:1000":TREE,"tree:10000":TREE,"tree:100000":TREE,"wide:100000":TREE,
 "flatstill:100000":[("-",1)],"treestill:100000":[("C",1),("P",1),("Pd",8),("Pd",14)],
 "cmd:300:4":[("-",1),("b",1),("-",14)],"cmds:300:4":[("-",1),("q",1),("q",14)],"tog:300:4":flecs("-"),
 "some:300:4:10":[("-",1),("q",1),("-",14),("q",14)],"some:300:4:2":[("-",1),("q",1),("-",14),("q",14)],
 "cmd:1:50000":[("-",1),("b",1)],
 "heavy:20000":flecs("-"),"heavymix:20000":flecs("-"),
}
def sh(cmd,env=env0):
    p=subprocess.run(cmd,capture_output=True,text=True,env=env,timeout=180)
    return float(p.stdout) if p.returncode==0 and p.stdout.strip() else None
res={}
for load,fl in L.items():
    if FILTER and load not in FILTER: continue
    jobs={f"icicle {w}":(lambda w=w: sh(["node","--import",ROOT+"/packages/host-node/src/engine-hooks.ts",H+"icicle/bench.mts",ROOT,str(w)],{**env0,"BENCH":load})) for w in (0,8,14)}
    for v,t in fl: jobs[f"flecs {v} {t}"]=(lambda v=v,t=t: sh([H+"bench/bench",load,v,str(t)]))
    for v in sorted({v for v,t in fl if t==1 and v not in("q",)}): jobs[f"wasm {v}"]=(lambda v=v: sh(["node","--no-warnings",H+"bench/wasm.mjs",load,v]))
    got={k:[] for k in jobs}; ks=list(jobs)
    for i in range(ROUNDS):
        for k in (ks if i%2==0 else ks[::-1]):
            while os.getloadavg()[0]>8: time.sleep(5)
            t=jobs[k]()
            if t is not None: got[k].append(t)
    res[load]=got
    print(load,flush=True)
    for k,x in got.items(): print(f"   {k:12} "+(f"{statistics.median(x):9.4f} [{min(x):.4f}-{max(x):.4f}] n={len(x)}" if x else "failed"),flush=True)
    json.dump(res,open(H+("res.json" if not FILTER else "res-part.json"),"w"))
