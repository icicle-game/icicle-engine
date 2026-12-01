import {createRequire} from "node:module";
const pw=createRequire("/home/loki/Workspace/icicle-game/icicle-ecs-core/package.json")("playwright");
for(const kind of ["chromium","webkit","firefox"]){const b=await pw[kind].launch({headless:true,args:kind==="chromium"?["--disable-gpu"]:[]});
for(const max of [65536,32768,16384,4096]){const p=await b.newPage();await p.goto("http://127.0.0.1:18200/");
const r=await p.evaluate((max)=>{const k=[];for(let i=0;i<600;i++){try{k.push(new WebAssembly.Memory({initial:256,maximum:max,shared:true}));}catch(e){return i+" "+e;}}return ">=600";},max);console.log(kind,max*64/1024+"MiB",r);await p.close();}
await b.close();}
