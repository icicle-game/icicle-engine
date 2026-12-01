import * as k from "/home/loki/Workspace/icicle-game/icicle-ecs-core/packages/core/src/index.ts";
const st=document.querySelector("#status")!;
const T=k.defineComponent("t.T",{s:k.fixedString(16),x:k.f32,v:k.vec3f});
const M=k.defineMessage?.("t.M",{n:k.u32});
async function one(n:number){
 const sys=k.defineSystem({id:"t.s",on:k.Update,params:{q:k.query([k.write(T)]),cmd:k.commands()},run({q,cmd}:any){q.forEach((t:any)=>{t.x+=1;});cmd.spawn([T,{s:"hé日"}],[k.Transform,{}]);}});
 const app=k.createApp({plugins:[k.TransformPlugin,k.definePlugin({name:"t",register:[T,sys]})]});
 await app.start();for(let i=0;i<n;i++)app.step(1/60);
 let c=0,s="";app.world.query(k.query([k.read(T)])).forEach((t:any)=>{c+=t.x;s=t.s;});
 const h=k.worldHash(app.world).hash;
 return {app,c,s,h,kind:app.registryReport().executor.kind};
}
async function main(){
 const out:any={ua:navigator.userAgent.slice(-30),iso:crossOriginIsolated};
 const t=performance.now();
 const a=await one(50);out.first=performance.now()-t;out.c=a.c;out.s=a.s;out.h=a.h;out.kind=a.kind;await a.app.dispose();
 const n=+(new URLSearchParams(location.search).get("n")??0);
 const keep=new URLSearchParams(location.search).has("keep");const kept=[];
 const t1=performance.now();
 for(let i=0;i<n;i++){try{const b=await one(1);if(keep)kept.push(b.app);else await b.app.dispose();}catch(e){out.failed=i+": "+e;break;}
  if(i%50===0)await new Promise(r=>setTimeout(r,0));}
 out.loop=n&&(performance.now()-t1);
 st.textContent=JSON.stringify(out);
}
main().catch(e=>{st.textContent="FAILED "+e+" "+e?.stack;});
