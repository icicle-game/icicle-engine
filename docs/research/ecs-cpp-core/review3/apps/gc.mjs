const l=await (await fetch(`http://127.0.0.1:${process.argv[2]??9229}/json/list`)).json();
const ws=new WebSocket(l[0].webSocketDebuggerUrl);await new Promise(r=>ws.onopen=r);let id=0;
const c=(method,params={})=>new Promise(r=>{const n=++id;const h=e=>{const m=JSON.parse(e.data);if(m.id===n){ws.removeEventListener("message",h);r(m.result);}};ws.addEventListener("message",h);ws.send(JSON.stringify({id:n,method,params}));});
for(let i=0;i<4;i++){await c("HeapProfiler.collectGarbage");await new Promise(r=>setTimeout(r,500));}
const m=await c("Runtime.evaluate",{expression:"JSON.stringify(process.memoryUsage())",returnByValue:true});console.log(m.result.value);
const ev=await c("Runtime.evaluate",{expression:"WebAssembly.Memory.prototype",objectGroup:"g"});
const q=await c("Runtime.queryObjects",{prototypeObjectId:ev.result.objectId});
const n=await c("Runtime.callFunctionOn",{objectId:q.objects.objectId,functionDeclaration:"function(){return this.length+' '+this.slice(0,300).map(m=>m.buffer instanceof SharedArrayBuffer?'S':'U').join('')}",returnByValue:true});console.log("Memories",n.result.value);
ws.close();
