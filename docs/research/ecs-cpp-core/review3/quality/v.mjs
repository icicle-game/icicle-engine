import {readFileSync} from 'fs';
const memory=new WebAssembly.Memory({initial:256,maximum:65536,shared:true});
const go=()=>new WebAssembly.Instance(new WebAssembly.Module(readFileSync('v.wasm')),{env:{memory}});
const i=go(); console.log('t', [0,1,2,3].map(i.exports.t));
new Uint32Array(memory.buffer)[256]=777; console.log('after header write', i.exports.t(0), Array.from(new Uint32Array(memory.buffer,1024,4)));
