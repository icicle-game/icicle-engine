import { createRequire } from "node:module";
import { probe } from "./probe.js";

const require = createRequire(`${process.argv[2]}/`);
const webgpu = require("webgpu");
Object.assign(globalThis, webgpu.globals);
const flags = process.argv.slice(3);
const gpu = webgpu.create(flags);
const r = await probe(gpu, `dawn.node [${flags.join(" ")}]`);
console.log(JSON.stringify(r));
process.exit(0);
