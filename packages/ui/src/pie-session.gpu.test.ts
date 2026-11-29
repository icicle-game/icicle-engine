import {
  ChildOf,
  type ComponentOf,
  defineComponent,
  definePlugin,
  defineResource,
  defineSystem,
  type Entity,
  FixedUpdate,
  f32,
  type Host,
  type HostInputEvent,
  i32,
  type Optional,
  type PresentationTarget,
  query,
  type ResourceOf,
  Rng,
  resMut,
  SceneId,
  Startup,
  Time,
  Transform,
  Update,
  u32,
  world,
  worldHash,
  write,
} from "@icicle-engine/core";
import { camera3d, RenderPlugins, RenderViews, Visibility } from "@icicle-engine/render";
import { expect, test } from "vitest";
import { createPieEditorSession, uiHudCamera } from "./index.ts";

const Health: ComponentOf<{ readonly hp: number }> = defineComponent("pietest.Health", {
  hp: f32.default(100),
});

const Doomed: ComponentOf<{ readonly ticksLeft: number }> = defineComponent("pietest.Doomed", {
  ticksLeft: i32.default(1),
});

const Projectile: ComponentOf<{ readonly speed: number }> = defineComponent("pietest.Projectile", {
  speed: f32.default(5),
});

const RoundState: ResourceOf<{ readonly round: number; readonly fixedTicks: number }> =
  defineResource("pietest.RoundState", {
    round: u32.default(1),
    fixedTicks: u32.default(0),
  });

function createPieTestGamePlugin() {
  // Per-session closure state tracked to prove Play #2 gets fresh start() without leaking Play #1.
  let startupRuns = 0;
  let updateRuns = 0;
  let activeSessionClosureCounter = 0;

  const plugin = definePlugin({
    name: "pietest",
    requires: [RenderPlugins],
    register: [
      Health,
      Doomed,
      Projectile,
      RoundState,
      defineSystem({
        id: "pietest.startupSpawn",
        on: Startup,
        params: { w: world() },
        run({ w }) {
          startupRuns += 1;
          w.spawn(
            [SceneId, "procedural-banner"],
            [Transform, { translation: [0, 3, 0] }],
            [Health, { hp: 50 }],
          );
        },
      }),
      defineSystem({
        id: "pietest.fixedStep",
        on: FixedUpdate,
        params: { round: resMut(RoundState) },
        run({ round }) {
          round.fixedTicks += 1;
        },
      }),
      defineSystem({
        id: "pietest.updateSim",
        on: Update,
        params: {
          w: world(),
          round: resMut(RoundState),
          healthQ: query([write(Health), write(Transform)]),
          doomedQ: query([write(Doomed)]),
        },
        run({ w, round, healthQ, doomedQ }) {
          updateRuns += 1;
          activeSessionClosureCounter += 1;
          round.round += 1;

          // Mutate Health, Transform, Visibility, and spawn a runtime projectile every frame.
          healthQ.forEach((h, tx, e) => {
            h.hp -= 5;
            tx.translation = [tx.translation[0] + 1, tx.translation[1], tx.translation[2]];
            const vis = w.get(e, Visibility);
            if (vis) {
              w.insert(e, Visibility, { mode: vis.mode === "hidden" ? "inherited" : "hidden" });
            }
          });

          const toDespawn: Entity[] = [];
          doomedQ.forEach((d, e) => {
            d.ticksLeft -= 1;
            if (d.ticksLeft <= 0) toDespawn.push(e);
          });
          for (const e of toDespawn) {
            if (w.alive(e)) w.despawn(e);
          }

          w.spawn([Transform, { translation: [updateRuns, 0, 0] }], [Projectile, { speed: 12 }]);
        },
      }),
    ],
    start() {
      activeSessionClosureCounter = 0;
    },
  });

  return {
    plugin,
    get startupRuns() {
      return startupRuns;
    },
    get updateRuns() {
      return updateRuns;
    },
    get activeSessionClosureCounter() {
      return activeSessionClosureCounter;
    },
  };
}

function makeMockPresentationHost(): {
  readonly host: Host;
  readonly canvas: { width: number; height: number };
  readonly configuredDevices: GPUDevice[];
  readonly unconfigureCalls: () => number;
} {
  const configuredDevices: GPUDevice[] = [];
  let unconfigured = 0;
  let currentDevice: Optional<GPUDevice>;
  let backing: Optional<GPUTexture>;
  const canvas = { width: 480, height: 320 };

  const target: PresentationTarget = {
    canvas: canvas as unknown as HTMLCanvasElement,
    scaleFactor: 1,
    configure(config) {
      backing?.destroy();
      backing = undefined;
      currentDevice = config.device;
      configuredDevices.push(config.device);
      return undefined;
    },
    unconfigure() {
      backing?.destroy();
      backing = undefined;
      currentDevice = undefined;
      unconfigured += 1;
      return undefined;
    },
    getCurrentTexture() {
      if (!currentDevice) throw new Error("PresentationTarget is not configured");
      if (!backing || backing.width !== canvas.width || backing.height !== canvas.height) {
        backing?.destroy();
        backing = currentDevice.createTexture({
          size: [canvas.width, canvas.height],
          format: "rgba8unorm",
          usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
        });
      }
      return backing;
    },
    present() {},
  };

  const host: Host = {
    name: "pie-test-gpu",
    sharedMemory: false,
    threads: false,
    canBlock: true,
    coreBudget: 2,
    gpu: navigator.gpu,
    presentationTargets: new Map([["main", target]]),
  };

  return { host, canvas, configuredDevices, unconfigureCalls: () => unconfigured };
}

test("createPieEditorSession enforces Unreal PIE dual-App isolation across spawn/despawn, custom components, resources, hierarchy, and repeatable Play/Stop cycles", async () => {
  const game = createPieTestGamePlugin();
  const { host, configuredDevices, unconfigureCalls } = makeMockPresentationHost();

  const session = createPieEditorSession({
    plugins: [game.plugin],
    host,
    configure: { "icicle.render": { width: 480, height: 320 } },
    editor: { window: "main", tooltipDelayMs: 0 },
  });

  try {
    await session.start();
    const editWorld = session.editApp.world;

    // Author initial scene inside the Edit World (camera, parent/child hero, doomed entity, custom resource).
    editWorld.spawn([SceneId, "main-cam"], ...camera3d({ clearColor: [0.05, 0.07, 0.11, 1] }), [
      Transform,
      { translation: [0, 0, 5] },
    ]);
    const parent = editWorld.spawn(
      [SceneId, "hero"],
      [Transform, { translation: [2, 1, 0] }],
      [Health, { hp: 100 }],
      [Visibility, { mode: "inherited" }],
    );
    const child = editWorld.spawn(
      [SceneId, "hero-sword"],
      [Transform, { translation: [0.5, 0, 0] }],
      [ChildOf, { parent }],
    );
    const doomed = editWorld.spawn(
      [SceneId, "breakable-crate"],
      [Transform, { translation: [-3, 0, 0] }],
      [Doomed, { ticksLeft: 1 }],
    );
    editWorld.insertResource(RoundState, { round: 1, fixedTicks: 0 });

    // 1. Edit Mode: Startup/Update/FixedUpdate NEVER run and worldHash stays strictly invariant.
    await session.tick(1 / 60);
    const hashBeforePlay = worldHash(editWorld).hash;
    await session.tick(1 / 60);
    await session.tick(1 / 60);

    expect(session.editApp.mode).toBe("edit");
    expect(session.app).toBe(session.editApp);
    expect(session.playApp).toBeUndefined();
    expect(game.startupRuns).toBe(0);
    expect(game.updateRuns).toBe(0);
    expect(editWorld.resource(Time).frame).toBe(0);
    expect(editWorld.resource(Time).elapsed).toBe(0);
    expect(worldHash(editWorld).hash).toBe(hashBeforePlay);

    // 2. Enter Play Mode: launches isolated Play App, clones full Scene, runs Startup + FixedUpdate + Update.
    await session.enterPlay();
    await session.tick(1 / 60);
    await session.tick(1 / 60);
    await session.tick(1 / 60);

    expect(session.playApp).toBeDefined();
    expect(session.playApp).not.toBe(session.editApp);
    expect(session.playApp?.mode).toBe("play");
    expect(session.app).toBe(session.playApp);
    expect(session.state.playMode).toBe("playing");
    expect(game.startupRuns).toBe(1);
    expect(game.updateRuns).toBeGreaterThanOrEqual(3);

    const playWorld = session.playApp?.world;
    expect(playWorld).toBeDefined();
    if (!playWorld) return;
    expect(playWorld.resource(Time).frame).toBeGreaterThanOrEqual(3);
    expect(playWorld.resource(RoundState).round).toBeGreaterThan(1);
    expect(playWorld.resource(RoundState).fixedTicks).toBeGreaterThanOrEqual(1);

    // Play World spawned procedural + projectile entities, mutated hero hp/transform/visibility, and despawned crate!
    const collectEntities = (w: typeof playWorld): Entity[] => {
      const out: Entity[] = [];
      const visit = (e: Entity) => {
        out.push(e);
        for (const c of w.children(e)) visit(c);
      };
      for (const r of w.roots()) visit(r);
      return out;
    };
    const playRootsAndKids = collectEntities(playWorld);
    const playHero = playRootsAndKids.find((e) => playWorld.get(e, SceneId) === "hero");
    const playBanner = playRootsAndKids.find(
      (e) => playWorld.get(e, SceneId) === "procedural-banner",
    );
    const playCrate = playRootsAndKids.find((e) => playWorld.get(e, SceneId) === "breakable-crate");
    expect(playHero).toBeDefined();
    expect(playBanner).toBeDefined();
    expect(playCrate).toBeUndefined();
    if (playHero !== undefined) {
      expect(playWorld.get(playHero, Health)?.hp).toBeLessThan(100);
      expect(playWorld.get(playHero, Transform)?.translation[0]).toBeGreaterThan(2);
    }

    // Even while Play is running, Edit World is 100% untouched!
    expect(worldHash(editWorld).hash).toBe(hashBeforePlay);

    // 3. Pause freezes Play World; Step advances exactly 1 frame.
    session.pausePlay();
    expect(session.state.playMode).toBe("paused");
    const pausedFrame = playWorld.resource(Time).frame;
    await session.tick(1 / 60);
    await session.tick(1 / 60);
    expect(playWorld.resource(Time).frame).toBe(pausedFrame);

    session.stepPlay();
    await session.tick(1 / 60);
    expect(playWorld.resource(Time).frame).toBe(pausedFrame + 1);
    await session.tick(1 / 60);
    expect(playWorld.resource(Time).frame).toBe(pausedFrame + 1);

    // 4. Stop destroys Play App completely and rebinds PresentationTarget back to Edit App's GPUDevice!
    await session.exitPlay();
    expect(session.playApp).toBeUndefined();
    expect(session.app).toBe(session.editApp);
    expect(session.state.playMode).toBe("edit");
    expect(unconfigureCalls()).toBeGreaterThanOrEqual(2);
    expect(configuredDevices[configuredDevices.length - 1]).toBe(configuredDevices[0]);

    // Tick Edit Mode after Stop — worldHash, entities, components, hierarchy, and resources are 100% intact!
    await session.tick(1 / 60);
    expect(worldHash(editWorld).hash).toBe(hashBeforePlay);
    expect(editWorld.alive(parent)).toBe(true);
    expect(editWorld.alive(child)).toBe(true);
    expect(editWorld.alive(doomed)).toBe(true);
    expect(editWorld.children(parent)).toEqual([child]);
    expect(editWorld.get(parent, Health)?.hp).toBe(100);
    expect(editWorld.get(parent, Visibility)?.mode).toBe("inherited");
    expect(editWorld.get(parent, Transform)?.translation).toEqual([2, 1, 0]);
    expect(editWorld.resource(RoundState).round).toBe(1);
    expect(editWorld.resource(RoundState).fixedTicks).toBe(0);
    expect(editWorld.resource(Time).frame).toBe(0);

    // 5. Edit-to-Play propagation & clean repeatable Play #2 (fresh Time=0, fresh Startup, fresh closure state).
    editWorld.insert(parent, Health, { hp: 42 });
    const addedInEdit = editWorld.spawn(
      [SceneId, "authored-after-stop"],
      [Transform, { translation: [9, 0, 0] }],
    );
    const hashAfterEdit = worldHash(editWorld).hash;
    expect(hashAfterEdit).not.toBe(hashBeforePlay);

    await session.enterPlay({ paused: true });
    await session.tick(1 / 60);
    expect(session.playApp).toBeDefined();
    expect(game.startupRuns).toBe(2);
    expect(game.activeSessionClosureCounter).toBe(1);
    const play2World = session.playApp?.world;
    expect(play2World?.resource(Time).frame).toBe(1);

    if (play2World) {
      const play2Entities = collectEntities(play2World);
      const hero2 = play2Entities.find((e) => play2World.get(e, SceneId) === "hero");
      const authored2 = play2Entities.find(
        (e) => play2World.get(e, SceneId) === "authored-after-stop",
      );
      expect(hero2).toBeDefined();
      expect(authored2).toBeDefined();
      // Started from 42 and stepped exactly 1 frame (-5 => 37).
      if (hero2 !== undefined) expect(play2World.get(hero2, Health)?.hp).toBe(37);
    }

    await session.exitPlay();
    expect(session.playApp).toBeUndefined();
    expect(editWorld.alive(addedInEdit)).toBe(true);
    expect(editWorld.get(parent, Health)?.hp).toBe(42);
    expect(worldHash(editWorld).hash).toBe(hashAfterEdit);
  } finally {
    await session.dispose();
  }
});

test("PIE preserves game-authored UI HUD cameras, Rng isolation, external upscaling sharpness, ViewMode switching, Play-time resize, and error rollback", async () => {
  let failOnSecondStart = false;
  let startCount = 0;
  const rngPlugin = definePlugin({
    name: "piefault",
    requires: [RenderPlugins],
    register: [
      defineSystem({
        id: "piefault.burnRng",
        on: Update,
        params: { rng: resMut(Rng) },
        run({ rng }) {
          rng.state = (rng.state + 777) >>> 0;
        },
      }),
    ],
    start() {
      startCount += 1;
      if (failOnSecondStart && startCount >= 2) {
        throw new Error("Simulated Play startup failure");
      }
    },
  });

  const { host, canvas, configuredDevices } = makeMockPresentationHost();
  const session = createPieEditorSession({
    plugins: [rngPlugin],
    host,
    configure: { "icicle.render": { width: 480, height: 320 } },
    editor: { window: "main", tooltipDelayMs: 0 },
  });

  try {
    await session.start();
    const editWorld = session.editApp.world;
    editWorld.spawn([SceneId, "main-cam"], ...camera3d({ clearColor: [0.05, 0.07, 0.11, 1] }), [
      Transform,
      { translation: [0, 0, 5] },
    ]);
    // Game-authored HUD camera (distinct from Editor's internal HUD camera) must survive PIE cloning!
    editWorld.spawn([SceneId, "game-hud"], ...uiHudCamera({ order: 50 }), [Transform, {}]);

    // External upscaling configured before frame 1 with custom sharpness (0.6) must propagate into Play & Stop!
    const editViews = editWorld.resource(RenderViews);
    editViews?.setUpscaling("main", {
      enabled: true,
      backend: "wgsl-fsr",
      quality: "balanced",
      sharpness: 0.6,
    });
    // Non-lit ViewMode in Edit Mode -> Play -> switch back to lit -> Stop must stay synced!
    session.state.viewMode = "normals";
    editViews?.setMode("main", "normals");

    const initialRng = editWorld.resource(Rng).state;
    const editHash = worldHash(editWorld).hash;

    // Enter Play BEFORE ticking Edit Mode even once (tests Frame-0 upscaling pull!).
    await session.enterPlay();
    expect(session.playApp).toBeDefined();
    if (!session.playApp) return;
    const playWorld = session.playApp.world;
    expect(playWorld.roots().some((e) => playWorld.get(e, SceneId) === "game-hud")).toBe(true);
    const playViews = playWorld.resource(RenderViews);
    expect(playViews?.upscalingSetting("main")).toEqual({
      enabled: true,
      backend: "wgsl-fsr",
      quality: "balanced",
      sharpness: 0.6,
    });
    expect(
      playViews?.modeOf(
        `camera-${playWorld.roots().find((e) => playWorld.get(e, SceneId) === "main-cam")}`,
      ),
    ).toBe("lit"); // Before extract; verify after tick!
    await session.tick(1 / 60);
    const playCam = playWorld.roots().find((e) => playWorld.get(e, SceneId) === "main-cam");
    expect(playViews?.modeOf(`camera-${playCam}`)).toBe("normals");
    expect(playWorld.resource(Rng).state).not.toBe(initialRng);

    // Switch back to lit during Play AND resize window during Play.
    session.state.viewMode = "lit";
    playViews?.setMode("main", "lit");
    expect(playViews?.modeOf(`camera-${playCam}`)).toBe("lit");
    canvas.width = 640;
    canvas.height = 400;
    await session.tick(1 / 60);
    expect(session.state.physicalWidth).toBe(640);
    expect(session.state.physicalHeight).toBe(400);

    // Stop: Edit World Rng & worldHash untouched, ViewMode synced to lit, upscaling sharpness preserved, NO resize bounce!
    await session.exitPlay();
    expect(editWorld.resource(Rng).state).toBe(initialRng);
    expect(worldHash(editWorld).hash).toBe(editHash);
    expect(editViews?.upscalingSetting("main")).toEqual({
      enabled: true,
      backend: "wgsl-fsr",
      quality: "balanced",
      sharpness: 0.6,
    });
    await session.tick(1 / 60);
    expect(session.state.physicalWidth).toBe(640);
    expect(session.state.physicalHeight).toBe(400);
    const editCam = editWorld.roots().find((e) => editWorld.get(e, SceneId) === "main-cam");
    expect(editViews?.modeOf(`camera-${editCam}`)).toBe("lit");

    // Failed Play startup via UI transition rolls back PresentationTarget to Edit App cleanly & sets errorBanner without throwing tick()!
    failOnSecondStart = true;
    session.state.pendingPlayTransition = "play";
    await session.tick(1 / 60);
    expect(session.playApp).toBeUndefined();
    expect(session.state.playMode).toBe("edit");
    expect(session.state.errorBanner).toContain("Simulated Play startup failure");
    expect(configuredDevices[configuredDevices.length - 1]).toBe(configuredDevices[0]);
    // Edit App still renders cleanly after failed Play rollback!
    await session.tick(1 / 60);
  } finally {
    await session.dispose();
  }
});

test("enterPlay and exitPlay immediately refresh UiTree layout so first-frame First input hits active World without manual tree.layout()", async () => {
  const queue: HostInputEvent[] = [];
  const { host: baseHost } = makeMockPresentationHost();
  const host: Host = {
    ...baseHost,
    input: { drain: () => queue.splice(0, queue.length) },
  };
  const gamePlugin = definePlugin({
    name: "pielayout",
    requires: [RenderPlugins],
  });
  const session = createPieEditorSession({
    plugins: [gamePlugin],
    host,
    configure: { "icicle.render": { width: 480, height: 320 } },
    editor: { window: "main", tooltipDelayMs: 0 },
  });

  const pushClick = (id: string) => {
    const laid = session.state.tree.findLayout(id);
    expect(laid).toBeDefined();
    if (!laid) return;
    const s = session.state.tree.scale || 1;
    const cx = (laid.x + laid.width / 2) * s;
    const cy = (laid.y + laid.height / 2) * s;
    queue.push(
      {
        kind: "pointer",
        window: "main",
        phase: "move",
        pointerId: 1,
        x: cx,
        y: cy,
        button: -1,
        buttons: 0,
        modifiers: 0,
      },
      {
        kind: "pointer",
        window: "main",
        phase: "down",
        pointerId: 1,
        x: cx,
        y: cy,
        button: 0,
        buttons: 1,
        modifiers: 0,
      },
      {
        kind: "pointer",
        window: "main",
        phase: "up",
        pointerId: 1,
        x: cx,
        y: cy,
        button: 0,
        buttons: 0,
        modifiers: 0,
      },
    );
  };

  try {
    await session.start();
    const editWorld = session.editApp.world;
    editWorld.spawn([SceneId, "cam"], ...camera3d({ clearColor: [0.05, 0.07, 0.11, 1] }), [
      Transform,
      { translation: [0, 0, 5] },
    ]);
    await session.tick(1 / 60);
    const editHash = worldHash(editWorld).hash;
    const editRootsBefore = editWorld.roots().length;

    // 1. Immediately after enterPlay() — WITHOUT calling tree.layout() — click Hierarchy "+" (new entity).
    // First-frame input must spawn ONLY inside playApp.world, leaving editApp.world untouched!
    await session.enterPlay();
    const playRootsBefore = session.playApp?.world.roots().length ?? 0;
    pushClick("hier-btn-spawn");
    await session.tick(1 / 60);
    expect(session.playApp?.world.roots().length).toBe(playRootsBefore + 1);
    expect(editWorld.roots().length).toBe(editRootsBefore);
    expect(worldHash(editWorld).hash).toBe(editHash);

    // 2. Immediately after exitPlay() — WITHOUT calling tree.layout() — click Hierarchy "+" (new entity).
    // First-frame input must spawn inside editApp.world (NOT disposed playApp.world) and record Edit Undo!
    await session.exitPlay();
    pushClick("hier-btn-spawn");
    await session.tick(1 / 60);
    expect(editWorld.roots().length).toBe(editRootsBefore + 1);
    expect(session.state.undo.canUndo).toBe(true);
  } finally {
    await session.dispose();
  }
});
