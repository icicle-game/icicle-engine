import {createRequire} from "node:module";import {execSync} from "node:child_process";import {readFileSync} from "node:fs";
const pw=createRequire("/home/loki/Workspace/icicle-game/icicle-ecs-core/package.json")("playwright");
const [,,url,n,tag]=process.argv;
const b=await pw.chromium.launch({headless:true,channel:"chromium",args:["--enable-unsafe-webgpu","--enable-features=Vulkan","--use-angle=vulkan","--disable-gpu-rasterization"]});
const p=await b.newPage();const errs=new Set();p.on("console",m=>/error|warn/.test(m.type())&&!/404/.test(m.text())&&errs.add(m.text().slice(0,200)));
const mem=()=>{const me=process.pid;const out=execSync("ps -eo pid,ppid,rss,vsz,args").toString().split("\n").filter(l=>/type=renderer/.test(l)&&!/extension-process/.test(l));
 const kids=execSync("ps -eo pid,ppid").toString().split("\n").map(l=>l.trim().split(/\s+/).map(Number));const par=new Map(kids);const mine=pid=>{for(let k=pid,i=0;k>1&&i<12;i++){if(k===me)return true;k=par.get(k);}return false;};
 return out.filter(l=>mine(+l.trim().split(/\s+/)[0])).map(l=>{const f=l.trim().split(/\s+/);return `rss ${(f[2]/1024)|0}MB vsz ${(f[3]/1048576)|0}GB`;}).join(" | ");};
for(let i=0;i<n;i++){const t=Date.now();await p.goto(url);try{await p.waitForFunction(()=>/Running|focused|frame/.test(document.querySelector("#status")?.textContent??""),undefined,{timeout:15000});}catch(e){console.log(i,"FAILED",await p.textContent("#status"));}
 if(i===0)await new Promise(r=>setTimeout(r,3000));else await new Promise(r=>setTimeout(r,300));
 if(i%10===0||i===n-1)console.log(tag,i,Date.now()-t,mem());}
console.log([...errs].join("\n"));await b.close();
