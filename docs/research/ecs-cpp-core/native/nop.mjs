const m={exports:{}};process.dlopen(m,process.argv[2]);const {nop}=m.exports;
for(let r=0;r<5;r++){const s=performance.now();let x=0;for(let i=0;i<1e7;i++)x+=nop(i,1,2,3,4,5,6,7,8,9,10,11);console.log(((performance.now()-s)/10).toFixed(2),"ns",x)}
