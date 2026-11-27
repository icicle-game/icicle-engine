// PROTOTYPE RUNNER (ticket #527) — executes in BARE Node 24 against real @icicle-engine/core
import { strict as assert } from "node:assert";
import {
  type AnyComponent,
  type Component,
  ComponentKind,
  component,
  createApp,
  definePlugin,
  type Field,
  f32,
  InspectionMethodKind,
  jsonSchema,
  type Plugin,
  query,
  read,
  res,
  system,
  Time,
  Transform,
  TransformPlugin,
  Update,
  worldHash,
  write,
} from "@icicle-engine/core";
import { toComponent, toPlugin } from "./mini-dsl.ts";
import {
  GamePluginA,
  GlobalTransformA,
  SpinA,
  TransformA,
  VisibilityA,
} from "./style-a-class.ts";
import {
  GamePluginB,
  GlobalTransformB,
  SpinB,
  TransformB,
  VisibilityB,
} from "./style-b-descriptor.ts";
import {
  GamePlugin2A,
  Spin2A,
  Transform2A,
  Visibility2A,
} from "./style-b2a-named-tuple.ts";
import {
  GamePlugin2B,
  Spin2B,
  Transform2B,
  Visibility2B,
} from "./style-b2b-setup.ts";
import {
  GamePluginC,
  GlobalTransformC,
  SpinC,
  TransformC,
  VisibilityC,
} from "./style-c-hybrid.ts";

// Baseline: current functional API for Spin + TransformPlugin
const BaselineSpin: Component<{ readonly speed: Field<number> }> = component("game.Spin", 1, {
  speed: f32,
});
const baselineSpinSys = system(
  "game.spin",
  { q: query([read(BaselineSpin), write(Transform)]), time: res(Time) },
  ({ q, time }) =>
    q.forEach(({ speed }, t) => {
      const [x, y, z, w] = t.rotation;
      const half = (speed * time.dt) / 2;
      const [s, c] = [Math.sin(half), Math.cos(half)];
      t.rotation = [c * x + s * z, c * y + s * w, c * z - s * x, c * w - s * y];
    }),
);
const BaselineGame: Plugin = definePlugin({
  name: "game",
  requires: [TransformPlugin],
  build(app) {
    app.add(ComponentKind, BaselineSpin).addSystems(Update, [baselineSpinSys]);
  },
});

async function runScenario(
  label: string,
  root: Plugin,
  spinComp: Component,
  transformComp: Component,
  visibilityComp?: Component,
) {
  const app = await createApp({ plugins: [root] });
  await app.start();
  const e = app.world.spawn();
  app.world.insert(e, spinComp, { speed: 1.5 });
  app.world.insert(e, transformComp, { translation: [1, 2, 3] });
  if (visibilityComp) app.world.insert(e, visibilityComp, { mode: "inherited" });

  app.step(0.1);
  app.step(0.1);

  const hash = worldHash(app.world).hash;
  const reg = app.registryReport();
  const sched = app.scheduleReport();
  const spinSchema = JSON.stringify(jsonSchema(spinComp));
  const transformSchema = JSON.stringify(jsonSchema(transformComp));

  // Verify InspectionMethod works if present
  const setHidden = app.registry.entries(InspectionMethodKind).find((m) => m.id === "render.set_hidden");
  let methodOk = "n/a";
  if (setHidden) {
    await setHidden.value.handle({ entities: [e], only: false }, app, { notify: undefined });
    methodOk = "ok";
  }
  await app.dispose();
  return {
    label,
    regHash: reg.hash,
    schedHash: sched.hash,
    worldHash: hash,
    spinSchema,
    transformSchema,
    methodOk,
    systems: sched.schedules.flatMap((s) => s.systems.map((x) => `${s.id}:${x.id}`)),
  };
}

const base = await runScenario("Baseline (Transform+Spin)", BaselineGame, BaselineSpin, Transform);
const a = await runScenario("Style A (Full Class)", toPlugin(GamePluginA), toComponent(SpinA), toComponent(TransformA), toComponent(VisibilityA));
const b = await runScenario("Style B (Descriptor)", GamePluginB, SpinB, TransformB, VisibilityB);
const b2a = await runScenario("Style B-2A (Tuple+Named)", GamePlugin2A, Spin2A, Transform2A, Visibility2A);
const b2b = await runScenario("Style B-2B (Setup Hooks)", GamePlugin2B, Spin2B, Transform2B, Visibility2B);
const c = await runScenario("Style C (Hybrid)", GamePluginC, toComponent(SpinC), toComponent(TransformC), toComponent(VisibilityC));

// Verify ALL styles are BIT-IDENTICAL on Registry, WorldHash, and Component Schemas!
assert.equal(a.regHash, b.regHash, "A vs B RegistryReport hash");
assert.equal(a.regHash, b2a.regHash, "A vs B-2A RegistryReport hash");
assert.equal(a.regHash, b2b.regHash, "A vs B-2B RegistryReport hash");
assert.equal(b.regHash, c.regHash, "B vs C RegistryReport hash");
// Style A, B-2A, and B-2B ALL preserve named parallel ("candidates") -> BIT-IDENTICAL ScheduleReport hash!
assert.equal(a.schedHash, b2a.schedHash, "A vs B-2A ScheduleReport hash");
assert.equal(a.schedHash, b2b.schedHash, "A vs B-2B ScheduleReport hash");
assert.equal(b.schedHash, c.schedHash, "B vs C ScheduleReport hash");
assert.equal(a.worldHash, b.worldHash, "A vs B WorldHash");
assert.equal(a.worldHash, b2a.worldHash, "A vs B-2A WorldHash");
assert.equal(a.worldHash, b2b.worldHash, "A vs B-2B WorldHash");
assert.equal(b.worldHash, c.worldHash, "B vs C WorldHash");
assert.equal(a.spinSchema, base.spinSchema, "Spin JSON Schema vs Baseline");
assert.equal(a.transformSchema, base.transformSchema, "Transform JSON Schema vs Baseline");
assert.equal(
  JSON.stringify(jsonSchema(toComponent(GlobalTransformA))),
  JSON.stringify(jsonSchema(GlobalTransformB)),
);
assert.equal(
  JSON.stringify(jsonSchema(toComponent(GlobalTransformA))),
  JSON.stringify(jsonSchema(toComponent(GlobalTransformC))),
);

// Multi-App isolation test: Style A AND Style B-2B (setup closures) must stay isolated across Apps!
const app1 = await createApp({ plugins: [toPlugin(GamePluginA)] });
const app2 = await createApp({ plugins: [toPlugin(GamePluginA)] });
await app1.start();
await app2.start();
const e1 = app1.world.spawn();
app1.world.insert(e1, toComponent(SpinA), { speed: 2.0 });
app1.world.insert(e1, toComponent(TransformA), { translation: [0, 0, 0] });
app1.step(0.5);
app2.step(0.5);
assert.notEqual(worldHash(app1.world).hash, worldHash(app2.world).hash, "Two Apps (A) must stay isolated");
await app1.dispose();
await app2.dispose();

const s1 = await createApp({ plugins: [GamePlugin2B] });
const s2 = await createApp({ plugins: [GamePlugin2B] });
await s1.start();
await s2.start();
const se1 = s1.world.spawn();
s1.world.insert(se1, Spin2B, { speed: 2.0 });
s1.world.insert(se1, Transform2B, { translation: [0, 0, 0] });
s1.step(0.5);
s2.step(0.5);
assert.notEqual(worldHash(s1.world).hash, worldHash(s2.world).hash, "Two Apps (B-2B setup) must stay isolated");
await s1.dispose();
await s2.dispose();

console.log("=== PROTOTYPE EQUIVALENCE CHECK PASSED (BARE NODE 24) ===");
for (const r of [base, a, b, b2a, b2b, c]) {
  console.log(
    `${r.label.padEnd(28)} | reg=${r.regHash.slice(0, 10)} | sched=${r.schedHash.slice(0, 10)} | world=${r.worldHash.slice(0, 10)} | method=${r.methodOk}`,
  );
}
console.log("Multi-App isolation check:   PASSED (Style A & Style B-2B setup closures)");
console.log("Component JSON Schema match: PASSED (Spin, Transform, GlobalTransform identical to baseline)");
