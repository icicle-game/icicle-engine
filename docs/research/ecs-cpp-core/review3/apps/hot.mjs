import {readFileSync,writeFileSync} from "node:fs";
const side=process.argv[2];const port=side==="new"?19100:19101;let id=0;
const rpc=async(app,method,params={})=>{const r=await fetch(`http://127.0.0.1:${port}/__icicle/rpc/${app}`,{method:"POST",headers:{"content-type":"application/json"},body:JSON.stringify({jsonrpc:"2.0",id:++id,method,params}),signal:AbortSignal.timeout(60000)});const j=await r.json();if(j.error)throw new Error(method+": "+JSON.stringify(j.error).slice(0,300));return j.result;};
const sleep=ms=>new Promise(r=>setTimeout(r,ms));
for(let i=0;i<60;i++){try{await rpc("editor","editor.state");break;}catch{await sleep(500);}}
const f=`proj3d-${side}/src/game.ts`;const orig=readFileSync(f,"utf8");
const gen=async(a="main")=>(await rpc("main","host.apps")).find(x=>x.appId===a)?.generation;
const run=id=>rpc("editor","editor.run_command",{id});
console.log("hash",(await rpc("main","world.hash")).hash,"gen",await gen());
await rpc("main","world.spawn_entity",{components:{"icicle.Transform":{translation:[9,8,7]},"icicle.SceneId":"kept"}}).catch(e=>console.log(e.message));
const marks=[];
for(let k=1;k<=5;k++){
 writeFileSync(f,orig.replace("(speed * time.dt) / 2",`(speed * time.dt * ${k}) / 2`));
 const g=await gen();for(let i=0;i<60&&(await gen())===g;i++)await sleep(200);
 marks.push([k,await gen(),(await rpc("main","world.query",{with:["icicle.Transform"],limit:1})).total]);
}
console.log("edit reloads",JSON.stringify(marks));
// schema change: new component
writeFileSync(f,orig.replace("speed: f32,","speed: f32, extra: f32,").replace("register: [Spin, spin]","register: [Spin, spin, Extra]").replace("const spin =",'export const Extra = defineComponent("game.Extra",{a:f32});\nconst spin ='));
let g=await gen();for(let i=0;i<60&&(await gen())===g;i++)await sleep(200);
console.log("schema reload gen",await gen(),JSON.stringify((await rpc("main","world.query",{with:["game.Spin"],fields:["game.Spin"],limit:2}).catch(e=>e.message))).slice(0,300));
// broken then fixed
writeFileSync(f,orig+"\nthrow new Error('boom');");await sleep(1500);console.log("broken",JSON.stringify(await rpc("main","host.apps")).slice(0,300));
writeFileSync(f,orig);g=await gen();for(let i=0;i<30&&(await gen())===g;i++)await sleep(200);console.log("fixed gen",await gen());
await run("play.toggle");for(let i=0;i<100&&(await gen("play"))===undefined;i++)await sleep(100);
await sleep(500);
for(let k=1;k<=3;k++){const pg=await gen("play");writeFileSync(f,orig.replace("(speed * time.dt) / 2",`(speed * time.dt * ${k+1}) / 2`));for(let i=0;i<50&&(await gen("play"))===pg;i++)await sleep(200);console.log("play reload",k,await gen("play"),(await rpc("play","app.info").catch(e=>({e:e.message}))).frame);}
writeFileSync(f,orig);await sleep(1500);await run("play.toggle");await sleep(1500);
console.log("end",(await rpc("main","world.hash")).hash,JSON.stringify((await rpc("main","host.apps")).map(a=>[a.appId,a.status])));
for (const a of ["main","editor"]) {const l=await rpc(a,"log.read",{});console.log(a,l.records.filter(r=>r.level!=="info").slice(0,5).map(r=>r.level+": "+(r.msg??r.message).slice(0,200)).join("\n"));}
