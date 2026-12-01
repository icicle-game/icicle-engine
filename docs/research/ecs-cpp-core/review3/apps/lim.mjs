for(const max of [65536,16384,4096]){try{new WebAssembly.Memory({initial:256,maximum:max,shared:true});console.log(max,"ok")}catch(e){console.log(max,e.message)}}
