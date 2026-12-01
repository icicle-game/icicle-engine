import {readFileSync} from 'fs';
const memory=new WebAssembly.Memory({initial:256,maximum:65536,shared:true});
const i=new WebAssembly.Instance(new WebAssembly.Module(readFileSync('v.wasm')),{env:{memory}});
const w=new Uint32Array(memory.buffer); for(let k=0;k<w.length-4;k++) if(w[k]==3&&w[k+1]==1&&w[k+2]==4) {console.log('table at byte',k*4); w[k]=777; console.log(i.exports.t(0));}
