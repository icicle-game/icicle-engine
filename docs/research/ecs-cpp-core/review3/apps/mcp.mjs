import {createRequire} from "node:module";import {spawn} from "node:child_process";
const R=process.argv[2];const proj=process.argv[3];
const c=spawn("node",[R+"/packages/mcp/src/bin.ts",proj,"--adapter","software"],{stdio:["pipe","pipe","pipe"],env:{...process.env,ICICLE_CONFIG_DIR:process.cwd()+"/cfg-mcp"}});
let buf="";const wait=new Map();let id=0;c.stderr.on("data",d=>process.env.V&&process.stderr.write(d));
c.stdout.on("data",d=>{buf+=d;let i;while((i=buf.indexOf("\n"))>=0){const l=buf.slice(0,i);buf=buf.slice(i+1);const m=JSON.parse(l);wait.get(m.id)?.(m);}});
const call=(method,params={})=>new Promise((res,rej)=>{const n=++id;wait.set(n,res);c.stdin.write(JSON.stringify({jsonrpc:"2.0",id:n,method,params})+"\n");setTimeout(()=>rej(new Error("timeout "+method)),40000).unref();});
try{
const init=await call("initialize",{protocolVersion:"2025-06-18",capabilities:{},clientInfo:{name:"t",version:"0"}});c.stdin.write(JSON.stringify({jsonrpc:"2.0",method:"notifications/initialized"})+"\n");
const t=(await call("tools/list")).result.tools;console.log(t.length,t.map(x=>x.name).join(" ").slice(0,1200));
const tool=async(n,a)=>{const r=await call("tools/call",{name:n,arguments:a});return (r.result?.content?.[0]?.text??JSON.stringify(r)).slice(0,400);};
globalThis.tool=tool;
for(const [n,a] of JSON.parse(process.argv[4]??"[]"))console.log(n,JSON.stringify(a),"->",await tool(n,a));
}catch(e){console.log(e.message)}
c.kill();setTimeout(()=>process.exit(),500);
