#include "/home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/core/native/ecs.cpp"
EXPORT("r4") void r4(const f32*t,f32*o,const u32*m){placeRoots4(t,o,m);}
EXPORT("ch") void ch(const f32*p,const f32*t,f32*o,const u32*m){placeChild(p,t,o,(u32x4){m[0],m[1],m[2],m[3]});}
