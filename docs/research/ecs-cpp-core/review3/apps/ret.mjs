import {readFileSync} from "node:fs";
const s=JSON.parse(readFileSync(process.argv[2],"utf8"));const name=process.argv[3];const want=+(process.argv[4]??3);
const nf=s.snapshot.meta.node_fields.length,ef=3,N=s.nodes,E=s.edges,S=s.strings;const et=s.snapshot.meta.edge_types[0];
const cnt=N.length/nf;const first=new Uint32Array(cnt+1);let p=0;for(let i=0;i<cnt;i++){first[i]=p;p+=N[i*nf+4];}first[cnt]=p;
const par=new Int32Array(cnt).fill(-1),pe=new Int32Array(cnt);const q=[0];par[0]=0;
for(let h=0;h<q.length;h++){const n=q[h];for(let e=first[n];e<first[n+1];e++){const t=et[E[e*ef]];if(t==="weak"||(t==="internal"&&/part of key/.test(S[E[e*ef+1]])&&S[N[n*nf+1]]===""))continue;const to=E[e*ef+2]/nf;if(par[to]<0){par[to]=n;pe[to]=e;q.push(to);}}}
const found=[];for(let i=0;i<cnt;i++)if(S[N[i*nf+1]]===name&&par[i]>=0&&N[i*nf]!==1)found.push(i);
console.log(name,found.length);
for(let k=0;k<want&&k<found.length;k++){const idx=found[Math.floor((k+0.5)*found.length/want)];let i=idx;const out=[];for(let d=0;d<30&&i!==0;d++){const e=pe[i];const t=et[E[e*ef]];const nm=t==="element"||t==="hidden"?`[${E[e*ef+1]}]`:S[E[e*ef+1]];out.push(`${S[N[i*nf+1]].slice(0,50)} <-${t}:${String(nm).slice(0,60)}-`);i=par[i];}
console.log(out.join("\n  ")+"\n");}
