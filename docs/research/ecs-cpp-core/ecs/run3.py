import os, statistics, subprocess, json, time, shutil
H=os.path.expanduser("~/.cache/icicle-flecs/"); G=os.path.expanduser("~/Workspace/icicle-game/")
R={"main":G+"icicle-engine","wasm":G+"icicle-wasm-ecs"}
env0={**os.environ,"TMPDIR":os.path.expanduser("~/.cache/icicle-tmp")}
for r in R.values(): os.makedirs(r+"/.icicle/scratch",exist_ok=True); shutil.copy(H+"icicle/plugin.ts",r+"/.icicle/scratch/bench-flecs-plugin.ts")
L={"flat:1000":[("-",1),("-",8)],"flat:100000":[("-",1),("-",14)],"arch:300:4":[("-",1)],"arch:1200:1":[("-",1)],"tree:1000":[("P",1),("Pr",14)],"tree:100000":[("P",1),("Pd",14)],"wide:100000":[("C",1),("Pd",14)],"flatstill:100000":[("-",1)],"treestill:100000":[("Pd",14)],
"cmd:300:4":[("-",1)],"cmds:300:4":[("q",1)],"tog:300:4":[("-",1)],"some:300:4:10":[("-",1)],"some:300:4:2":[("-",1)],"cmd:1:50000":[("-",1),("b",1)],"heavy:20000":[("-",8)],"flat:10000":[("-",1)],"tree:10000":[("P",1)]}
def sh(c,e=env0):
    p=subprocess.run(c,capture_output=True,text=True,env=e,timeout=240); return float(p.stdout) if p.returncode==0 and p.stdout.strip() else None
res={}
for load,fl in L.items():
    jobs={f"{n} {w}":(lambda n=n,w=w: sh(["node","--import",R[n]+"/packages/host-node/src/engine-hooks.ts",H+"icicle/bench.mts",R[n],str(w)],{**env0,"BENCH":load})) for w in (0,8,14) for n in ("main","wasm")}
    for v,t in fl: jobs[f"flecs {v} {t}"]=(lambda v=v,t=t: sh([H+"bench/bench",load,v,str(t)]))
    got={k:[] for k in jobs}; ks=list(jobs)
    for i in range(5):
        for k in (ks if i%2==0 else ks[::-1]):
            while os.getloadavg()[0]>8: time.sleep(5)
            t=jobs[k]()
            if t is not None: got[k].append(t)
    res[load]=got; print(load,flush=True)
    for k,x in got.items(): print(f"   {k:12} "+(f"{statistics.median(x):9.4f} [{min(x):.4f}-{max(x):.4f}] n={len(x)}" if x else "failed"),flush=True)
    json.dump(res,open(os.path.expanduser("~/.cache/icicle-ecs/res3.json"),"w"))
