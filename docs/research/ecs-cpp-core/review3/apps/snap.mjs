import {createWriteStream} from "node:fs";
const l=await (await fetch(`http://127.0.0.1:${process.argv[2]??9229}/json/list`)).json();
const ws=new WebSocket(l[0].webSocketDebuggerUrl);await new Promise(r=>ws.onopen=r);const f=createWriteStream(process.argv[3]);
ws.addEventListener("message",e=>{const m=JSON.parse(e.data);if(m.method==="HeapProfiler.addHeapSnapshotChunk")f.write(m.params.chunk);if(m.id===1){f.end(()=>process.exit());}});
ws.send(JSON.stringify({id:1,method:"HeapProfiler.takeHeapSnapshot",params:{reportProgress:false}}));
