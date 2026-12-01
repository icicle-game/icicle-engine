import {createRequire} from "node:module";
const req=createRequire("/home/loki/Workspace/icicle-game/icicle-ecs-core/package.json");
const pw=req("playwright");
const [,,kind,url,secs,tag,reloads]=process.argv;
const args=kind==="chromium"?[...(process.env.NOGPU?["--disable-gpu"]:[]),"--enable-unsafe-webgpu","--enable-features=Vulkan","--use-angle=vulkan","--disable-gpu-rasterization"]:[];
const b=await pw[kind].launch({headless:true,args,...(kind==="chromium"&&{channel:"chromium"}),...(kind==="firefox"&&{firefoxUserPrefs:{"dom.webgpu.enabled":true,"dom.webgpu.workers.enabled":true}})});
const p=await b.newPage();
const logs=[];p.on("console",m=>logs.push(m.type()+": "+m.text().slice(0,300)));p.on("pageerror",e=>logs.push("PAGEERROR "+e.message.slice(0,400)));
const t0=Date.now();
for(let r=0;r<=(+reloads||0);r++){
await p.goto(url);
let running;
for(let i=0;i<(reloads?20:+secs)*10;i++){await new Promise(r=>setTimeout(r,100));const s=await p.evaluate(()=>document.querySelector("#status")?.textContent);if(!running&&s&&!/Starting/.test(s)){running=Date.now()-t0;if(reloads){break;}}}
const st=await p.evaluate(()=>[document.querySelector("#status")?.textContent,crossOriginIsolated,typeof SharedArrayBuffer]);
if(!reloads||r%10===0||/fail|error|Starting/i.test(st[0]??""))console.log(kind,tag,r,"firstStatus",running,JSON.stringify(st));
}
if(tag)await p.screenshot({path:`runs/${tag}-${kind}.png`,timeout:8000}).catch(e=>console.log("shot",e.message.slice(0,80)));
console.log([...new Set(logs)].slice(0,15).join("\n"));
await Promise.race([b.close(),new Promise(r=>setTimeout(r,5000))]);process.exit(0);
