// Runs the shipped icicle-browser.js for the tests, over stand-ins for the parts of a browser it touches.
// Arguments: the module's URL and "page" or "worker", the place where the game runs. In a worker it gets its canvas from the page.
// Each line on stdin is a request: ["page", code] runs code beside the page's objects, [name, ...args] calls the game's half of the module.
import { createInterface } from "node:readline";
import { Worker, isMainThread, parentPort, workerData } from "node:worker_threads";
import { gpu, recording } from "./RecordingGpu.mjs";

const define = (values) => {
  for (const [name, value] of Object.entries(values)) Object.defineProperty(globalThis, name, { value, configurable: true, writable: true });
};
const answer = async (work) => {
  try { return { result: await work() ?? null }; } catch (err) { return { error: String(err) }; }
};

// Calls the module where the game runs. JSON carries no bytes, so they travel as base64.
function gameCall(js) {
  const own = (data) => Uint8Array.from(Buffer.from(data, "base64")); // Not a part of a buffer that others share.
  const withBytes = {
    inputDrainBin(length) {
      const bytes = new Uint8Array(length);
      const written = js.inputDrainBin(bytes);
      return [written, Buffer.from(bytes.subarray(0, Math.max(0, written))).toString("base64")];
    },
    audioLoadClip: (id, clip, data) => js.audioLoadClip(id, clip, own(data)),
    audioPlayVoice: (id, voice, clip, offset, mix) => js.audioPlayVoice(id, voice, clip, offset, own(mix)),
    audioUpdateVoices: (id, changes) => js.audioUpdateVoices(id, own(changes)),
    audioSetRoom: (id, room, left, right) => js.audioSetRoom(id, room, own(left), own(right)),
    gpuReplayCommands: (data) => js.gpuReplayCommands(Buffer.from(data, "base64")),
    gpuQueueWriteBuffer: (queue, buffer, offset, data) => js.gpuQueueWriteBuffer(queue, buffer, offset, Buffer.from(data, "base64")),
    gpuQueueWriteTexture: (queue, descriptor, data) => js.gpuQueueWriteTexture(queue, descriptor, Buffer.from(data, "base64")),
    gpuBufferReadMappedRange: (...range) => Buffer.from(js.gpuBufferReadMappedRange(...range)).toString("base64"),
    gpuBufferWriteMappedRange: (buffer, offset, data) => js.gpuBufferWriteMappedRange(buffer, offset, Buffer.from(data, "base64")),
  };
  return ([name, ...args]) => answer(() => (withBytes[name] ?? js[name])(...args));
}

if (!isMainThread) {
  const scope = new EventTarget();
  define({
    addEventListener: scope.addEventListener.bind(scope),
    removeEventListener: scope.removeEventListener.bind(scope),
    postMessage: (data, transfer) => parentPort.postMessage(data, transfer),
    OffscreenCanvas: class { getContext() { return null; } },
  });
  const js = await import(workerData);
  js.receiveCanvas();
  const call = gameCall(js);
  parentPort.on("message", async (data) => {
    if (data.request) {
      parentPort.postMessage({ answer: await call(data.request) });
      return;
    }
    if (data.canvas) data.canvas = Object.assign(new OffscreenCanvas(), data.canvas);
    scope.dispatchEvent(Object.assign(new Event("message"), { data }));
  });
} else {
  const [module, place] = process.argv.slice(2);
  const page = makePage();
  define(page.globals);
  const js = await import(module);
  let call = gameCall(js);
  if (place === "worker") {
    const thread = new Worker(new URL(import.meta.url), { workerData: module });
    page.objects.worker = {
      addEventListener: (type, listener) => thread.on(type, (data) => listener({ data })),
      // Node cannot transfer the stand-in for an OffscreenCanvas, so the thread gets a copy.
      postMessage: (data, transfer = []) => thread.postMessage(data, transfer.filter((item) => item instanceof ArrayBuffer)),
      fail: () => thread.emit("error", new Error("the worker failed")),
    };
    js.giveCanvasToWorker("#icicle-canvas", page.objects.worker, "dotnet.js");
    let done;
    thread.on("message", (data) => data.answer && done(data.answer));
    call = (request) => new Promise((resolve) => {
      done = resolve;
      thread.postMessage({ request });
    });
  }
  const run = Object.getPrototypeOf(async () => {}).constructor;
  for await (const line of createInterface({ input: process.stdin })) {
    const request = JSON.parse(line);
    const reply = request[0] === "page"
      ? await answer(() => new run(...Object.keys(page.objects), "js", request[1])(...Object.values(page.objects), js))
      : await call(request);
    console.log(JSON.stringify(reply));
  }
  process.exit();
}

function makePage() {
  const fire = (target, type, props) => {
    const event = Object.assign(new Event(type, { cancelable: true }), props);
    target.dispatchEvent(event);
    return event;
  };
  const observers = new Set(), frames = [], pads = [], failures = [], started = [];
  const clipboard = { text: "", failure: null };
  const window = new EventTarget();
  const document = Object.assign(new EventTarget(), {
    defaultView: window, hidden: false, focused: true, pointerLockElement: null,
    hasFocus: () => document.focused,
    exitPointerLock() { this.pointerLockElement = null; },
    createElement: () => new Element(),
    getElementById: () => null,
    querySelector: (selector) => (selector === "#icicle-canvas" ? canvas : null),
  });

  class Element extends EventTarget {
    ownerDocument = document;
    style = {};
    value = "";
    children = [];
    rect = { left: 0, top: 0, width: 0, height: 0 };
    #attributes = new Map();
    getAttribute(name) { return this.#attributes.get(name) ?? null; }
    setAttribute(name, value) { this.#attributes.set(name, value); }
    getBoundingClientRect() { return this.rect; }
    appendChild(child) { this.children.push(child); }
    remove() { document.body.children = document.body.children.filter((child) => child !== this); }
    focus() { this.#focusMoves(this); }
    blur() { if (document.activeElement === this) this.#focusMoves(document.body); }
    #focusMoves(next) {
      const last = document.activeElement;
      if (last === next) return;
      document.activeElement = next;
      fire(last, "blur", { relatedTarget: next === document.body ? null : next });
      fire(next, "focus", { relatedTarget: last });
    }
  }
  class Canvas extends Element {
    #size = { width: 300, height: 150 };
    #given = false;
    get width() { return this.#size.width; }
    get height() { return this.#size.height; }
    set width(value) { this.#resize("width", value); }
    set height(value) { this.#resize("height", value); }
    #resize(side, value) {
      if (this.#given) throw new DOMException("The canvas was transferred.", "InvalidStateError");
      this.#size[side] = value;
    }
    getContext() {
      if (this.#given) throw new DOMException("The canvas was transferred.", "InvalidStateError");
      return null;
    }
    setPointerCapture(id) { this.captured = id; }
    requestPointerLock() { document.pointerLockElement = this; }
    transferControlToOffscreen() {
      this.#given = true;
      return { ...this.#size };
    }
  }

  const canvas = new Canvas();
  canvas.rect = { left: 10, top: 20, width: 400, height: 300 };
  document.body = document.activeElement = new Element();
  window.addEventListener("icicle:failure", (e) => failures.push(e.detail));
  window.addEventListener("icicle:started", () => started.push(failures.length));
  const store = new Map();
  const localStorage = {
    get length() { return store.size; },
    key: (i) => [...store.keys()][i] ?? null,
    getItem: (key) => store.get(key) ?? null,
    setItem(key, value) {
      if (localStorage.full) throw new DOMException("The quota has been exceeded.", "QuotaExceededError");
      store.set(key, value);
    },
    removeItem: (key) => store.delete(key),
  };
  const audio = makeAudio();

  return {
    globals: {
      document, localStorage,
      addEventListener: window.addEventListener.bind(window),
      removeEventListener: window.removeEventListener.bind(window),
      dispatchEvent: window.dispatchEvent.bind(window),
      crossOriginIsolated: true,
      devicePixelRatio: 2,
      requestAnimationFrame: (callback) => frames.push(callback),
      ResizeObserver: class {
        constructor(callback) { this.callback = callback; }
        observe(target) { observers.add(this); this.target = target; }
        disconnect() { observers.delete(this); }
      },
      navigator: {
        gpu,
        getGamepads: () => pads,
        clipboard: {
          async readText() { if (clipboard.failure) throw new Error(clipboard.failure); return clipboard.text; },
          async writeText(text) { clipboard.text = text; },
        },
      },
      AudioContext: audio.Context,
      performance: { now: audio.now },
    },
    objects: {
      fire, window, document, canvas, pads, clipboard, localStorage, failures, started, audio, gpu: recording,
      frame: () => { for (const callback of frames.splice(0)) callback(performance.now()); },
      show(width, height) {
        Object.assign(canvas.rect, { width, height });
        for (const observer of observers) observer.callback([{ contentRect: observer.target.rect }]);
      },
    },
  };
}

function makeAudio() {
  class Param {
    #v = 0;
    get value() { return this.#v; }
    set value(v) {
      if (!Number.isFinite(v)) throw new TypeError("The provided float value is non-finite.");
      this.#v = Math.fround(v);
      this.glides = false;
    }
    // Time stands still here, so a glide has arrived at once.
    setTargetAtTime(v, when, constant) {
      if (!(constant > 0)) throw new RangeError("A glide needs time.");
      this.value = v;
      this.glides = true;
    }
  }
  // Decodes finish only when asked to, the latest first: a browser promises no order between two of them.
  const live = new Set(), decodes = [];
  let first = "running";
  // Time stands still until a test passes some, and that of a context also while it may not sound.
  let time = 0;
  const contexts = new Set();
  class Node {
    outs = [];
    constructor(kind, params = {}) { Object.assign(this, { kind, ...params }); }
    connect(node, output = 0, input = 0) { this.outs.push({ node, input }); return node; }
    disconnect(node) { this.outs = node ? this.outs.filter((out) => out.node !== node) : []; }
  }
  class Source extends Node {
    playbackRate = new Param();
    start(when, offset) { this.offset = offset; live.add(this); }
    stop() { live.delete(this); }
  }
  // A room as it rings after a click: what each ear hears of it, one after the other.
  const roomOf = (buffer) => buffer.channels.map((samples) => [...samples]);
  const mono = (channels) => channels.reduce((sum, c) => sum + c, 0) / channels.length;
  // Follows a sound of these channels through the nodes, and tells how much of it each ear hears and what it went through.
  function hear(source, channels) {
    const heard = { ears: [0, 0], glides: false, cutoff: null, rooms: [], place: null };
    const visit = (node, input, at) => {
      switch (node.kind) {
        case "gain":
          heard.glides ||= node.gain.glides;
          at = at.map((c) => c * node.gain.value);
          break;
        case "lowpass":
          if (node.channelCount !== 1 || node.channelCountMode !== "explicit") throw new Error("The filter takes two channels.");
          heard.cutoff = node.frequency.value;
          at = [mono(at)];
          break;
        case "convolver":
          if (node.normalize !== false) throw new Error("The browser would make the room as loud as it likes.");
          heard.rooms.push({ sent: mono(at), click: roomOf(node.buffer) });
          return;
        case "merger":
          at = input === 0 ? [mono(at), 0] : [0, mono(at)];
          break;
        case "panner":
          if (node.panningModel !== "HRTF" || node.rolloffFactor !== 0) throw new Error("The browser would pan, or fade by the distance.");
          heard.place = [node.positionX.value, node.positionY.value, node.positionZ.value];
          at = [mono(at)];
          break;
        case "destination":
          heard.ears[0] += at[0];
          heard.ears[1] += at.at(-1);
          break;
      }
      if (node.outs.length === 0 && node.kind !== "destination") throw new Error(`A ${node.kind} still gets a sound that nobody hears.`);
      for (const out of node.outs) visit(out.node, out.input, at);
    };
    for (const out of source.outs) visit(out.node, out.input, channels);
    return heard;
  }
  return {
    now: () => time * 1000,
    pass: (seconds) => {
      time += seconds;
      for (const context of contexts) if (context.state === "running") context.currentTime += seconds;
    },
    offsets: () => [...live].map((s) => s.offset),
    startsAs: (state) => { first = state; },
    Context: class {
      currentTime = 0;
      state = first; destination = new Node("destination");
      constructor({ sampleRate = 44100 } = {}) {
        this.sampleRate = sampleRate;
        contexts.add(this);
      }
      createGain() { return new Node("gain", { gain: new Param() }); }
      createBiquadFilter() { return new Node("lowpass", { frequency: new Param(), Q: new Param() }); }
      createChannelMerger() { return new Node("merger"); }
      createPanner() { return new Node("panner", { panningModel: "equalpower", rolloffFactor: 1, positionX: new Param(), positionY: new Param(), positionZ: new Param() }); }
      createConvolver() { return new Node("convolver"); }
      createBuffer(channels, length, sampleRate) {
        if (sampleRate !== this.sampleRate) throw new DOMException("The rates differ.", "NotSupportedError");
        const buffer = { channels: Array.from({ length: channels }, () => new Float32Array(length)) };
        buffer.copyToChannel = (samples, channel, start) => buffer.channels[channel].set(samples, start);
        return buffer;
      }
      createBufferSource() { return new Source("source"); }
      decodeAudioData(data) {
        const isAudio = Buffer.from(data).toString("latin1", 0, 4) === "RIFF";
        return new Promise((resolve, reject) => decodes.push(() =>
          isAudio ? resolve({ bytes: data.byteLength, duration: (data.byteLength - 44) / 96000 }) : reject(new DOMException("Unable to decode audio data", "EncodingError"))));
      }
      async #turn(state) {
        await undefined;
        this.state = state;
        this.onstatechange?.();
      }
      suspend() { return this.#turn("suspended"); }
      resume() { return this.#turn("running"); }
      close() { return this.#turn("closed"); }
    },
    async settle() {
      while (decodes.length) decodes.pop()();
      await new Promise(setImmediate);
    },
    playing: () => [...live].map((s) => ({ rate: s.playbackRate.value, bytes: s.buffer.bytes })),
    // What the one voice that plays makes of a sound with 1 in its left channel and 0.5 in its right one.
    heard: () => hear([...live][0], [1, 0.5]),
  };
}
