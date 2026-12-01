import os, statistics, subprocess, json, time, shutil
H=os.path.expanduser("~/.cache/icicle-flecs/"); G=os.path.expanduser("~/Workspace/icicle-game/"); D=os.path.expanduser("~/.cache/icicle-ecs/v2/")
R={"main":G+"icicle-engine","branch":G+"icicle-wasm-ecs"}
env0={k:v for k,v in {**os.environ,"TMPDIR":os.path.expanduser("~/.cache/icicle-tmp")}.items() if k not in("TS","W","TRACK")}
for r in R.values(): os.makedirs(r+"/.icicle/scratch",exist_ok=True); shutil.copy(D+"plugin.ts",r+"/.icicle/scratch/bench-flecs-plugin.ts")
one=[("-",1),("-",8),("-",14)]
L={"tree:100000":[("P",1),("Pd",8),("Pd",14)],"wide:100000":[("C",1),("Pd",8),("Pd",14)],"tree:10000":[("P",1),("Pr",8),("Pd",8),("Pr",14)],"tree:1000":[("P",1),("Pr",8),("Pr",14)],"flat:100000":one,"cmd:1:50000":one+[("b",1),("b",8),("b",14)],"cmd:300:4":one,"cmds:300:4":[("q",1),("q",8),("q",14)],"some:300:4:2":one,"some:300:4:10":one,"tog:300:4":one,"arch:1200:1":one,"arch:300:4":one}
def sh(c,e):
    try: p=subprocess.run(c,capture_output=True,text=True,env=e,timeout=60)
    except subprocess.TimeoutExpired: return print("TIMEOUT",c,flush=True)
    try: return float(p.stdout.split()[-1])
    except Exception: print("ERR",c,p.stderr[-300:],flush=True)
res={}
for load,fl in L.items():
    jobs={}
    for w in (0,8,14):
        for n,r in R.items(): jobs[f"{n} {w or 1}"]=lambda n=n,r=r,w=w: sh(["node","--import",r+"/packages/host-node/src/engine-hooks.ts",H+"icicle/bench.mts",r,str(w)],{**env0,"BENCH":load})
        t=w or 1
        jobs[f"cpp {t}"]=lambda t=t: sh([D+"bench",load,str(t)],env0)
        jobs[f"cppwasm {t}"]=lambda t=t: sh(["node",D+"wasm.mjs",load,str(t)],env0)
    for v,t in fl: jobs[f"flecs {v} {t}"]=lambda v=v,t=t: sh([H+"bench/bench",load,v,str(t)],env0)
    v=fl[0][0]
    if v!="q": jobs[f"flecswasm {v} 1"]=lambda v=v: sh(["node","--no-warnings",H+"bench/wasm.mjs",load,v],env0)
    got={k:[] for k in jobs}; ks=list(jobs)
    for i in range(5):
        for k in (ks if i%2==0 else ks[::-1]):
            while os.getloadavg()[0]>8: time.sleep(5)
            t=jobs[k]()
            if t is not None: got[k].append(t)
    res[load]=got; print(load,flush=True)
    for k,x in got.items(): print(f"   {k:14} "+(f"{statistics.median(x):9.4f} [{min(x):.4f}-{max(x):.4f}] n={len(x)}" if x else "failed"),flush=True)
    json.dump(res,open(D+"res5.json","w"))
