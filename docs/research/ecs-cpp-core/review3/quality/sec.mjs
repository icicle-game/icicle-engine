import {readFileSync} from 'fs';
let b; if(process.argv[2].endsWith('.ts')) b=Buffer.from(readFileSync(process.argv[2],'utf8').match(/"([A-Za-z0-9+/=]{1000,})"/)[1],'base64'); else b=readFileSync(process.argv[2]);
let p=8; const u=()=>{let r=0,s=0,x;do{x=b[p++];r|=(x&127)<<s;s+=7}while(x&128);return r>>>0};
while(p<b.length){const id=b[p++],n=u();console.log('section',id,n);p+=n}
