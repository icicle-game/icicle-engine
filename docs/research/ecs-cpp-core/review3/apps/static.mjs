import http from "node:http";import {readFile} from "node:fs/promises";import {join,extname} from "node:path";
const [,,root,port,iso,csp]=process.argv;
const T={".html":"text/html",".js":"text/javascript",".wasm":"application/wasm",".json":"application/json",".css":"text/css",".png":"image/png"};
http.createServer(async(q,s)=>{let p=decodeURIComponent(new URL(q.url,"http://x").pathname);if(p.endsWith("/"))p+="index.html";
try{const b=await readFile(join(root,p));const h={"content-type":T[extname(p)]??"application/octet-stream"};
if(iso==="1"){h["cross-origin-opener-policy"]="same-origin";h["cross-origin-embedder-policy"]="require-corp";h["cross-origin-resource-policy"]="same-origin";}
if(csp)h["content-security-policy"]=csp;
s.writeHead(200,h);s.end(b);}catch{s.writeHead(404);s.end("404 "+p);}}).listen(+port,"127.0.0.1",()=>console.log("up",port));
