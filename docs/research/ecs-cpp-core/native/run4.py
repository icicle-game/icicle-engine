import os, statistics, subprocess, json, time, shutil, sys
H=os.path.expanduser("~/.cache/icicle-flecs/"); G=os.path.expanduser("~/Workspace/icicle-game/"); D=os.path.expanduser("~/.cache/icicle-ecs/native/")
N=G+"icicle-native"
R={"main":(G+"icicle-engine",""),"wasm":(N,""),"cpp-v1":(N,D+"clang21-v1.node"),"cpp-v3":(N,D+"clang21-v3.node")}
env0={k:v for k,v in {**os.environ,"TMPDIR":os.path.expanduser("~/.cache/icicle-tmp")}.items() if k not in("ICICLE_NATIVE","KTIME")}
for r,_ in R.values(): os.makedirs(r+"/.icicle/scratch",exist_ok=True); shutil.copy(H+"icicle/plugin.ts",r+"/.icicle/scratch/bench-flecs-plugin.ts")
def T(*v): return [(x,t) for x in v for t in (1,8,14)]
L={"tree:100000":T("P","C","Cr","Pr","Pd"),"wide:100000":T("P","C","Cr","Pr","Pd"),"tree:10000":T("P","C","Pr","Pd"),"tree:1000":T("P","Pr","Pd"),"flat:100000":T("-"),"cmd:1:50000":T("-","b"),"cmd:300:4":T("-","b"),"cmds:300:4":T("-","q"),"some:300:4:2":T("-","q"),"some:300:4:10":T("-","q"),"tog:300:4":T("-"),"arch:1200:1":T("-"),"arch:300:4":T("-")}
def sh(c,e):
    try: p=subprocess.run(c,capture_output=True,text=True,env=e,timeout=60)
    except subprocess.TimeoutExpired: return print('TIMEOUT',c,flush=True)
    return [float(x) for x in p.stdout.split()] if p.returncode==0 and p.stdout.strip() else print("ERR",c,p.stderr[-300:],flush=True)
res={}
for load,fl in L.items():
    jobs={}
    def add(n,w,kt):
        r,nat=R[n]; e={**env0,"BENCH":load}
        if nat: e["ICICLE_NATIVE"]=nat
        if kt: e["KTIME"]="1"
        jobs[f"{n} {w}{' k' if kt else ''}"]=lambda: sh(["node","--import",r+"/packages/host-node/src/engine-hooks.ts",D+"bench-k.mts",r,str(w)],e)
    for w in (0,8,14):
        for n in R:
            if n!='cpp-v1' or not w: add(n,w,0)
    for n in ("wasm","cpp-v1","cpp-v3"): add(n,0,1)
    for v,t in fl: jobs[f"flecs {v} {t}"]=(lambda v=v,t=t: sh([H+"bench/bench",load,v,str(t)],env0))
    got={k:[] for k in jobs}; ks=list(jobs)
    for i in range(5):
        for k in (ks if i%2==0 else ks[::-1]):
            while os.getloadavg()[0]>8: time.sleep(5)
            t=jobs[k]()
            if t: got[k].append(t)
    res[load]=got; print(load,flush=True)
    for k,x in got.items():
        if not x: print("   ",k,"failed",flush=True); continue
        m=[statistics.median(c) for c in zip(*x)]
        print(f"   {k:13} {m[0]:9.4f} [{min(v[0] for v in x):.4f}-{max(v[0] for v in x):.4f}] n={len(x)}"+(f"  kernel {m[1]:.4f} calls {m[2]:.0f}" if len(m)>1 else ""),flush=True)
    json.dump(res,open(D+"res4.json","w"))
