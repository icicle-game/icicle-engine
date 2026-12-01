const C='/home/loki/Workspace/icicle-game/icicle-ecs-core/packages/core/src/';
const {createWorld}=await import(C+'world.ts');const {createRegistryBuilder}=await import(C+'registry.ts');
const {ComponentKind,defineComponent,f32}=await import(C+'component.ts');const {H,HEADER}=await import(C+'kernels.ts');
const {createWordCommands}=await import(C+'commands.ts');const {MessageKind}=await import(C+'message.ts');
const A=defineComponent('q.A',{x:f32},{track:true}), B=defineComponent('q.B',{x:f32});
const b=createRegistryBuilder(); b.add('q',ComponentKind,A); b.add('q',ComponentKind,B);
const memory=new WebAssembly.Memory({initial:256,maximum:256,shared:true});
const w=createWorld(b.build(),{memory,pageBytes:4096,chunkRows:4096});
const h=new Uint32Array(memory.buffer,HEADER,H.words);
w.spawn([A,{x:1}]);
const pre=Array.from({length:3000},()=>w.spawn([B]));for(const e of pre)w.despawn(e);h[H.heap]=2**24-64;
let thrown; let n=0; for(;n<100000;n++){ try{ w.spawn([A,{x:n}]); }catch(e){thrown=e;break;} }
console.log(n, thrown?.name, thrown?.message, 'rows', w.archetypes[0].chunks.reduce((s,c)=>s+c.length,0), 'roots', w.roots().length);
const half=[...w.archetypes[0].chunks[0].entities.subarray(0,2049)].at(-1); console.log('half alive',w.alive(half),'in roots',w.roots().includes(half)); h[H.heap]=2**23; try{w.despawn(half)}catch(e){console.log(e.message)} console.log('roots after despawn of it',w.roots().length);
const w2=createWorld(b.build(),{pageBytes:4096,chunkRows:64}); const h2=new Uint32Array(w2.kernels.memory.buffer,HEADER,H.words);
w2.spawn([B]); h2[H.chunkLimit]=1; const c=createWordCommands(w2); c.spawn([B]); c.spawn([A]); c.spawn([B]);
try{c.replay(w2)}catch(e){console.log(e.name,e.message)} console.log('after replay rows', w2.roots().length,'left',c.used);
