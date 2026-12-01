s=open('/home/loki/Workspace/icicle-game/icicle-ecs-core/packages/core/native/ecs.cpp').read()
a="  const u32 at = h.heap, end = at + ((bytes + 63) & ~63u);"
assert a in s
s=s.replace(a,"  const u32 at = h.heap, end = at + ((bytes + 63) & ~63u) + 64; unpoison(at, bytes);")
s=s.replace('static char *M;','static char *M; static void unpoison(u32,u32);')
open('ecs_rz.cpp','w').write(s)
