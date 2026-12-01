import os
p=os.path.expanduser("~/Workspace/icicle-game/icicle-native/packages/core/src/kernels.ts")
s=open(p).read()
s=s.replace('''  const { exports } = new WebAssembly.Instance''','''  const native = (globalThis as any).process?.env?.ICICLE_NATIVE;
  if (native) {
    const m: any = { exports: {} };
    (process as any).dlopen(m, native);
    m.exports.bind(memory.buffer);
    return timed({ memory, stack: thread + CPP_BYTES, depth: Math.floor((THREAD_BYTES - CPP_BYTES) / 12), propagate: m.exports.propagate, replay: m.exports.replay });
  }
  const { exports } = new WebAssembly.Instance''',1)
s=s.replace("  return {\n    memory,\n    stack","  return timed({\n    memory,\n    stack",1).replace('''    replay: exports.replay as Kernels["replay"],
  };''','''    replay: exports.replay as Kernels["replay"],
  });''',1)
s+='''
function timed(k: any): any {
  if (!(globalThis as any).process?.env?.KTIME) return k;
  const t = ((globalThis as any).ktime = { ms: 0, calls: 0 });
  const { propagate, replay } = k;
  return { ...k,
    propagate: (a: any, b: any, c: any, d: any, e: any, f: any, g: any, h: any, i: any, j: any, l: any, m: any) => { const s = performance.now(); const r = propagate(a, b, c, d, e, f, g, h, i, j, l, m); t.ms += performance.now() - s; t.calls++; return r; },
    replay: (a: any, b: any, c: any) => { const s = performance.now(); const r = replay(a, b, c); t.ms += performance.now() - s; t.calls++; return r; } };
}
'''
open(p,"w").write(s)
