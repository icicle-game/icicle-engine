import {readFileSync} from 'fs';
const C='/home/loki/Workspace/icicle-game/icicle-ecs-core/packages/core/';
const s=readFileSync(C+'native/ecs.cpp','utf8'); const k=await import(C+'src/kernels.ts');
const off=(name)=>{const body=s.match(new RegExp(`struct ${name} \\{\\n([\\s\\S]*?)\\n\\};`))[1].replace(/\/\/.*$/gm,''); let n=0; const o={};
 for(const m of body.matchAll(/(?:u32|P<.*>) ([^;]+);/g)) for(const f of m[1].split(',')){const [,id,len]=f.trim().match(/^(\w+)(?:\[(\d+)\])?$/); o[id]=n; n+=Number(len??1);} return {...o,_size:n};};
const h=off('Header'),a=off('Archetype'); for(const [n,v] of Object.entries(k.H)) if(h[n]!==v) console.log('H',n,v,h[n]); for(const [n,v] of Object.entries(k.A)) if(a[n]!==v) console.log('A',n,v,a[n]); console.log(h._size,a._size,k.ARCHETYPE);
