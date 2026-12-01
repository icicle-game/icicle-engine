// Exhaustive interleaving model of give() / serveLetters() at the granularity of shared-memory operations.
// Tasks 0..N-1, each 'L' (letter) or 'M' (message) chosen nondeterministically. SPIN is elided into the load before wait.
// FIFO per port; order between port and rest queue is free ("any") or port-first.
const N = +process.argv[2] || 7, STINT = 2, LONG = 3, WAKEFIX = process.argv[3] === "fix";
const key = JSON.stringify;
const init = { app: "idle", next: 0, done: 0, given: 0, waits: 0, kinds: [], port: [], rest: 0,
  w: { pc: "loop", ran: 0, tasks: 0, rests: false, seen: 0, ready: [] }, woke: false };
function* steps(s) {
  const c = () => structuredClone(s);
  // App
  if (s.app === "idle" && s.next < N && s.next - s.done < 2) for (const k of (s.next === 0 ? ["M"] : ["L", "M"])) {
    const n = c(); n.kinds[s.next] = k; n.given++; n.next++; n.app = k === "M" ? "post" : "check"; yield ["app give " + k + s.next, n]; }
  if (s.app === "post") { const n = c(); n.port.push(["run", s.next - 1]); n.app = "checkM"; yield ["app post run", n]; }
  if (s.app === "check" || s.app === "checkM") { const n = c(); n.app = "idle";
    if (s.waits === 1) { if (n.w.pc === "asleep") n.w.pc = "load"; } else if (s.app === "check") n.port.push(["wake"]);
    yield ["app check waits=" + s.waits, n]; }
  const w = s.w;
  if (w.pc === "loop") {
    if (s.port.length) { const n = c(); const m = n.port.shift(); if (m[0] === "run") { if (WAKEFIX && m[1] !== n.w.ran) { /* serve letters first */ while (n.w.ran < m[1]) { n.w.ran++; n.done++; } }
        if (m[1] !== n.w.ran) { yield ["BAD: run message for " + m[1] + " handled while task " + n.w.ran + " has not run", null]; return; } n.w.ran++; n.done++; } n.w.pc = "enter"; yield ["w " + m, n]; }
    if (s.rest > 0) { const n = c(); n.rest--; n.w.pc = "enter"; yield ["w rest msg", n]; }
  }
  if (w.pc === "enter") { const n = c(); n.waits = 1; n.w.tasks = 0; n.w.pc = "load"; yield ["w WAITS=1", n]; }
  if (w.pc === "load") { const n = c(); n.w.rests = false;
    if (s.given !== w.ran) { if (s.kinds[w.ran] === "M") n.w.pc = "leave"; else if (w.tasks === LONG) { n.w.rests = true; n.w.pc = "leave"; } else { n.w.tasks++; n.w.ran++; n.w.pc = "deliver"; } }
    else { n.w.seen = s.given; n.w.pc = "beforeWait"; } yield ["w load given", n]; }
  if (w.pc === "deliver") { const n = c(); n.done++; n.w.pc = "load"; yield ["w deliver", n]; }
  if (w.pc === "beforeWait") { const n = c(); if (w.tasks >= STINT) { n.w.rests = true; n.w.pc = "leave"; } else n.w.pc = s.given !== w.seen ? "load" : "asleep"; yield ["w wait?", n]; }
  if (w.pc === "asleep") { const n = c(); n.w.pc = "leave"; yield ["w timeout", n]; }
  if (w.pc === "leave") { const n = c(); n.waits = 0; n.w.pc = w.rests ? "postrest" : "stay"; yield ["w WAITS=0", n]; }
  if (w.pc === "postrest") { const n = c(); n.rest++; n.w.pc = "loop"; yield ["w post rest", n]; }
  if (w.pc === "stay") { const n = c(); n.w.pc = s.given !== w.ran && s.kinds[w.ran] === "L" ? "enter" : "loop"; yield ["w stay?", n]; }
}
const seen = new Map([[key(init), null]]); const q = [init]; let maxRest = 0;
const trace = (k, last) => { const t = [last]; while (seen.get(k)) { const [p, l] = seen.get(k); t.unshift(l); k = p; } return t.join("\n  "); };
while (q.length) { const s = q.shift(), k = key(s); let any = false; maxRest = Math.max(maxRest, s.rest);
  for (const [l, n] of steps(s)) { any = true; if (!n) { console.log("VIOLATION after", seen.size, "states:\n  " + trace(k, l)); process.exit(1); } const kk = key(n); if (!seen.has(kk)) { seen.set(kk, [k, l]); q.push(n); } }
  if (!any && s.done < N) { console.log("STUCK (lost wakeup):\n  " + trace(k, key(s))); process.exit(1); } }
console.log("ok", seen.size, "states; most rest messages at once", maxRest);
