// A WebGPU that writes down every call made on it. Its objects come from the specification's WebIDL, so they throw where a
// browser does. They also throw on a dictionary member that WebGPU does not have, which a browser ignores without a word.
//
// A call is written the way a page would write it, objects by their label. A dictionary member or a last argument that has its
// default value is left out: to WebGPU it is the same as an absent one.
import { readFileSync } from "node:fs";

// The specification has no multi draw. This is how Chromium declares it.
const MULTI_DRAW = `
partial interface GPURenderPassEncoder {
  undefined multiDrawIndirect(GPUBuffer indirectBuffer, GPUSize64 indirectOffset, GPUSize32 maxDrawCount,
    optional GPUBuffer drawCountBuffer, optional GPUSize64 drawCountBufferOffset = 0);
  undefined multiDrawIndexedIndirect(GPUBuffer indirectBuffer, GPUSize64 indirectOffset, GPUSize32 maxDrawCount,
    optional GPUBuffer drawCountBuffer, optional GPUSize64 drawCountBufferOffset = 0);
};`;

const idl = readIdl(readFileSync(new URL("WebGpu.idl", import.meta.url), "utf8") + MULTI_DRAW);
const calls = [];
const names = new WeakMap(), timesUsed = new Map();
const types = {};

class GpuObject extends EventTarget {
  #label;
  constructor(label = "") {
    super();
    this.#label = label;
    const name = label || new.target.name;
    const uses = (timesUsed.get(name) ?? 0) + 1;
    timesUsed.set(name, uses);
    names.set(this, uses === 1 ? name : `${name}#${uses}`);
  }
  get label() { return this.#label; }
  set label(value) {
    calls.push(`${names.get(this)}.label = ${say("USVString", value)}`);
    this.#label = value;
  }
}

// What a call does here besides being written down and making the object it returns.
const effects = {
  "GPU.getPreferredCanvasFormat": () => "bgra8unorm",
  "GPUAdapter.requestDevice"() {
    const device = new types.GPUDevice("device");
    const lost = new Promise((resolve) => { device.lose = resolve; });
    return Object.assign(device, { queue: new types.GPUQueue("queue"), scopes: [], lost });
  },
  "GPUDevice.destroy"() { this.lose({ reason: "destroyed", message: "" }); },
  "GPUDevice.pushErrorScope"() { this.scopes.push(null); },
  "GPUDevice.popErrorScope"() { return this.scopes.pop(); },
  "GPUDevice.createShaderModule"({ label, code }) {
    const module = Object.assign(new types.GPUShaderModule(label), { messages: [] });
    if (!code.includes("fn ")) {
      const error = { type: "error", message: "The shader does not parse." };
      module.messages.push(error);
      if (this.scopes.length) this.scopes[this.scopes.length - 1] ??= error;
      else this.dispatchEvent(Object.assign(new Event("uncapturederror"), { error }));
    }
    return module;
  },
  "GPUShaderModule.getCompilationInfo"() { return { messages: this.messages }; },
  "GPUBuffer.getMappedRange": (offset, size) => new ArrayBuffer(size),
};

for (const [name, { kind, members }] of idl) {
  if (kind !== "interface") continue;
  types[name] = { [name]: class extends GpuObject {} }[name];
  for (const { name: method, returns } of members) {
    const signatures = members.filter((member) => member.name === method).map((member) => member.args);
    const made = returns.replace(/^Promise<(.+?)\??>$/, "$1");
    types[name].prototype[method] = function (...args) {
      const run = () => {
        calls.push(`${names.get(this)}.${method}(${sayArguments(method, signatures, args)})`);
        const effect = effects[`${name}.${method}`];
        if (effect) return effect.apply(this, args);
        return types[made] && new types[made](args.at(-1)?.label);
      };
      return made === returns ? run() : new Promise((resolve) => resolve(run()));
    };
  }
}

export const gpu = new types.GPU("gpu");
export const recording = {
  calls, types,
  /** Forgets the calls and the names, so that new objects may have the labels of old ones. */
  reset() {
    calls.length = 0;
    timesUsed.clear();
  },
};

function sayArguments(method, signatures, args) {
  const given = args.slice(0, args.findLastIndex((arg) => arg !== undefined) + 1);
  const signature = signatures.find((s) => given.length <= s.length && s.slice(given.length).every((p) => p.need === "optional"));
  if (!signature) throw new TypeError(`${method} does not take ${given.length} arguments.`);
  const said = given.map((arg, i) => say(signature[i].type, arg));
  while (said.length && said.at(-1) === signature[said.length - 1].preset) said.pop();
  return said.join(", ");
}

function sayMembers(type, value) {
  const members = [];
  for (let at = type; at; at = idl.get(at).base) members.unshift(...idl.get(at).members);
  const unknown = Object.keys(value).find((key) => !members.some(({ name }) => name === key));
  if (unknown) throw new TypeError(`${type} has no "${unknown}".`);
  const said = [];
  for (const { need, type: memberType, name, preset } of members) {
    if (value[name] === undefined) {
      if (need) throw new TypeError(`${type} needs "${name}".`);
      continue;
    }
    const text = say(memberType, value[name]);
    if (text !== preset) said.push(`${name}: ${text}`);
  }
  return `{${said.join(", ")}}`;
}

const isPlain = (value) => value !== null && typeof value === "object" && Object.getPrototypeOf(value) === Object.prototype;
const isSequence = (value) => value !== null && typeof value === "object" && Symbol.iterator in value;

/** The text of a value given for an IDL type. */
function say(type, value) {
  const check = (fits) => {
    if (!fits) throw new TypeError(`${isPlain(value) ? JSON.stringify(value) : String(value)} is not a ${type}.`);
  };
  if (type.endsWith("?")) return value === null ? "null" : say(type.slice(0, -1), value);
  if (type.startsWith("(")) {
    const option = type.slice(1, -1).split(" or ").find((one) => {
      if (one.startsWith("sequence<")) return isSequence(value);
      switch (idl.get(one)?.kind) {
        case "interface": return value instanceof types[one];
        case "dictionary": return isPlain(value);
        case "enum": return typeof value === "string";
        default: return typeof value === "number";
      }
    });
    check(option);
    return say(option, value);
  }
  if (type.startsWith("sequence<")) {
    check(isSequence(value));
    return `[${Array.from(value, (item) => say(type.slice(9, -1), item)).join(", ")}]`;
  }
  if (type.startsWith("record<")) {
    check(isPlain(value));
    const itemType = type.slice(type.indexOf(", ") + 2, -1);
    return `{${Object.entries(value).map(([key, item]) => `${key}: ${say(itemType, item)}`).join(", ")}}`;
  }
  const known = idl.get(type);
  switch (known?.kind ?? type) {
    case "typedef": return say(known.type, value);
    case "interface":
      check(value instanceof types[type]);
      return names.get(value);
    case "dictionary":
      check(isPlain(value));
      return sayMembers(type, value);
    case "enum":
      check(known.values.includes(JSON.stringify(value)));
      return JSON.stringify(value);
    case "USVString":
    case "DOMString":
      check(typeof value === "string");
      return JSON.stringify(value);
    case "boolean":
      check(typeof value === "boolean");
      return String(value);
    case "double":
    case "float":
      check(Number.isFinite(value));
      return String(type === "float" ? Math.fround(value) : value);
    case "AllowSharedBufferSource":
      check(value instanceof Uint8Array);
      return `[${Array.from(value).join(", ")}]`;
    case "unsigned long":
      check(Number.isInteger(value) && value >= 0 && value < 2 ** 32);
      return String(value);
    case "long":
      check(Number.isInteger(value) && value >= -(2 ** 31) && value < 2 ** 31);
      return String(value);
    case "unsigned long long":
      check(Number.isSafeInteger(value) && value >= 0);
      return String(value);
    default: throw new Error(`The recorder does not know the IDL type ${type}.`);
  }
}

/** Reads the parts of WebIDL that the specification uses, by name; a mixin's members go to the interfaces that include it. */
function readIdl(source) {
  const text = source.replace(/\/\/.*/g, "").replace(/\[[A-Z][^\]]*\]/g, "").replace(/[ \t]+/g, " ");
  const found = new Map();
  const line = (part) => part.replace(/\s+/g, " ").trim();
  const variable = (part) => {
    const [, need, type, name, preset] = /^(?:(required|optional) )?(.+?) (\w+)(?: = (.+))?$/.exec(line(part));
    return { need, type, name, preset: preset?.startsWith("0x") ? String(Number(preset)) : preset };
  };
  for (const [, kind, name, base, body] of text.matchAll(/(interface mixin|interface|dictionary|enum)\s+(\w+)\s*(?::\s*(\w+)\s*)?\{(.*?)\n\};/gs)) {
    if (!found.has(name)) found.set(name, { kind, base, members: [], values: body.match(/"[^"]*"/g) });
    const { members } = found.get(name);
    for (const part of kind === "enum" ? [] : body.split(";").map(line).filter(Boolean)) {
      if (kind === "dictionary") members.push(variable(part));
      else if (!/^(readonly |attribute |constructor)/.test(part)) {
        const [, returns, method, args] = /^(.+?) (\w+)\((.*)\)$/.exec(part);
        members.push({ name: method, returns, args: args ? args.split(",").map(variable) : [] });
      }
    }
  }
  for (const [, name, mixin] of text.matchAll(/(\w+) includes (\w+);/g)) found.get(name)?.members.push(...found.get(mixin).members);
  for (const [, type, name] of text.matchAll(/typedef\s+([^;]+?)\s+(\w+);/g)) found.set(name, { kind: "typedef", type: line(type) });
  return found;
}
