import {readFileSync} from "node:fs";
const side=process.argv[2];const N=+process.argv[3]||50;const port=side==="new"?19100:19101;
let id=0;
const rpc=async(app,method,params={})=>{const r=await fetch(`http://127.0.0.1:${port}/__icicle/rpc/${app}`,{method:"POST",headers:{"content-type":"application/json"},body:JSON.stringify({jsonrpc:"2.0",id:++id,method,params}),signal:AbortSignal.timeout(60000)});const j=await r.json();if(j.error)throw new Error(method+" "+JSON.stringify(params)+": "+JSON.stringify(j.error).slice(0,300));return j.result;};
const cmd=(id,args)=>rpc("editor","editor.run_command",{id,...(args&&{args})});
const sleep=ms=>new Promise(r=>setTimeout(r,ms));
const pid=(await import("node:child_process")).execSync(`pgrep -P $(cat runs/ed-${side}.pid) -f bin.ts`).toString().trim();
const st=()=>readFileSync(`/proc/${pid}/status`,"utf8").match(/Vm(Size|RSS):\s+\d+/g).join(" ")+" threads "+readFileSync(`/proc/${pid}/status`,"utf8").match(/Threads:\s+(\d+)/)[1];
console.log(st());
const apps=async()=>JSON.stringify((await rpc("main","host.apps")));
console.log(await apps());
const h0=(await rpc("main","world.hash")).hash;console.log("hash",h0);
// edits + undo
const before=await rpc("main","world.query",{with:["icicle.Transform"],limit:50});
const es=before.entities??before.items??before.rows;console.log(JSON.stringify(before).slice(0,200));
try{await cmd("entity.create-empty");await cmd("entity.create-empty");
const h1=(await rpc("main","world.hash")).hash;
await cmd("edit.undo");await cmd("edit.undo");const h2=(await rpc("main","world.hash")).hash;await cmd("edit.redo");await cmd("edit.redo");const h3=(await rpc("main","world.hash")).hash;await cmd("edit.undo");await cmd("edit.undo");
console.log("undo",h0===h2,"redo",h1===h3,h1!==h0);
await cmd("selection.all");await cmd("entity.duplicate");await cmd("edit.undo");console.log("dup undo",(await rpc("main","world.hash")).hash===h0);
await cmd("selection.all");await cmd("entity.group");await cmd("edit.undo");console.log("group undo",(await rpc("main","world.hash")).hash===h0);
await cmd("selection.all");await cmd("entity.delete");await cmd("edit.undo");console.log("delete undo",(await rpc("main","world.hash")).hash===h0);}catch(e){console.log("EDIT",e.message)}
for(let i=0;i<N;i++){
 await cmd("play.toggle");
 let a;for(let k=0;k<100;k++){a=await rpc("main","host.apps");const s=JSON.stringify(a);if(/play/.test(s))break;await sleep(50);}
 await sleep(150);
 if(i===0)console.log("playing",JSON.stringify(a), JSON.stringify(await rpc("editor","editor.state")).match(/"play[^}]*}/)?.[0]);
 await cmd("play.toggle");
 for(let k=0;k<100;k++){const s=JSON.stringify(await rpc("main","host.apps"));if(!/"play"/.test(s))break;await sleep(50);}
 if(i%10===9)console.log(i+1,st(),(await rpc("main","world.hash")).hash===h0);
}
console.log(await apps());
const l=await rpc("editor","log.read",{}).catch(e=>e.message);console.log("log",JSON.stringify(l).slice(0,600));
