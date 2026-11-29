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
import {
  camera2d,
  camera3d,
  MeshRenderer,
  RenderPlugins,
  RenderViews,
  Visibility,
} from "@icicle-engine/render";
import { expect, test } from "vitest";
import { createPieEditorSession, uiHudCamera, worldMatrixOfEntity } from "./index.ts";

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

test("Scene tab uses an independent render-side camera that never follows the moving Game camera during Play Mode, while Game tab follows it", async () => {
  const queue: HostInputEvent[] = [];
  const { host: baseHost } = makeMockPresentationHost();
  const host: Host = {
    ...baseHost,
    input: { drain: () => queue.splice(0, queue.length) },
  };
  const movingCamPlugin = definePlugin({
    name: "piecam",
    requires: [RenderPlugins],
    register: [
      defineSystem({
        id: "piecam.moveGameCamera",
        on: Update,
        params: { w: world(), time: resMut(Time) },
        run({ w, time }) {
          for (const root of w.roots()) {
            if (w.get(root, SceneId) !== "game-cam") continue;
            const tx = w.get(root, Transform);
            if (tx) {
              w.insert(root, Transform, {
                ...tx,
                translation: [tx.translation[0] + 3.5 + time.elapsed, 8.0, 20.0],
              });
            }
          }
        },
      }),
    ],
  });

  const session = createPieEditorSession({
    plugins: [movingCamPlugin],
    host,
    configure: { "icicle.render": { width: 640, height: 360 } },
    editor: { window: "main", tooltipDelayMs: 0 },
  });

  const clickById = (id: string) => {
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
    const gameCam = editWorld.spawn(
      [SceneId, "game-cam"],
      ...camera3d({ clearColor: [0.05, 0.07, 0.11, 1] }),
      [Transform, { translation: [0, 2, 6] }],
    );
    const prop = editWorld.spawn(
      [SceneId, "prop-target"],
      [Transform, { translation: [4, 1, -2] }],
    );
    await session.tick(1 / 60);
    await session.tick(1 / 60);

    // 1. Edit Mode Scene tab: orbit, pan, wheel zoom, and F-frame move ONLY render-side Scene Camera,
    //    NEVER mutating the game-cam Entity's Transform or worldHash!
    const editHashBefore = worldHash(editWorld).hash;
    const editViews = editWorld.resource(RenderViews);
    expect(editViews?.hasOverride("main")).toBe(true);
    const initialScenePos = [...session.state.sceneCamera.position];
    const initialSceneRot = [...session.state.sceneCamera.rotation];

    const dragViewport = async (
      button: number,
      buttons: number,
      dx: number,
      dy: number,
      modifiers = 0,
    ) => {
      const vpSurf = session.state.tree.findLayout("vp-camera-surface");
      expect(vpSurf).toBeDefined();
      if (!vpSurf) return;
      const cx = vpSurf.x + vpSurf.width / 2;
      const cy = vpSurf.y + vpSurf.height / 2;
      queue.push(
        {
          kind: "pointer",
          window: "main",
          phase: "down",
          pointerId: 1,
          x: cx,
          y: cy,
          button,
          buttons,
          modifiers,
        },
        {
          kind: "pointer",
          window: "main",
          phase: "move",
          pointerId: 1,
          x: cx + dx,
          y: cy + dy,
          button: -1,
          buttons,
          modifiers,
        },
        {
          kind: "pointer",
          window: "main",
          phase: "up",
          pointerId: 1,
          x: cx + dx,
          y: cy + dy,
          button,
          buttons: 0,
          modifiers,
        },
      );
      await session.tick(1 / 60);
    };

    // Orbit (right-drag) changes sceneCamera.rotation.
    await dragViewport(2, 2, 60, -20);
    expect(session.state.sceneCamera.rotation).not.toEqual(initialSceneRot);

    // Pan (middle-drag) changes sceneCamera.position.
    const posAfterOrbit = [...session.state.sceneCamera.position];
    await dragViewport(1, 4, 40, -15);
    expect(session.state.sceneCamera.position).not.toEqual(posAfterOrbit);

    // Wheel zoom changes sceneCamera.position further.
    const posAfterPan = [...session.state.sceneCamera.position];
    const vpSurf = session.state.tree.findLayout("vp-camera-surface");
    if (vpSurf) {
      queue.push({
        kind: "wheel",
        window: "main",
        x: vpSurf.x + vpSurf.width / 2,
        y: vpSurf.y + vpSurf.height / 2,
        dx: 0,
        dy: -2,
        modifiers: 0,
      });
      await session.tick(1 / 60);
    }
    expect(session.state.sceneCamera.position).not.toEqual(posAfterPan);

    // Frame selected (`F`) aims sceneCamera at `prop` without touching World!
    session.state.selectedEntity = prop;
    queue.push({
      kind: "key",
      window: "main",
      phase: "down",
      code: "KeyF",
      key: "f",
      repeat: false,
      modifiers: 0,
    });
    await session.tick(1 / 60);
    expect(session.state.sceneCamera.position[0]).toBeCloseTo(4 + 4.5, 2);
    expect(session.state.sceneCamera.position).not.toEqual(initialScenePos);

    expect(editWorld.get(gameCam, Transform)?.translation).toEqual([0, 2, 6]);
    expect(worldHash(editWorld).hash).toBe(editHashBefore);
    const sceneCamPosBeforePlay = [...session.state.sceneCamera.position];

    // 2. Enter Play Mode while staying on the Scene tab: game-cam moves far away every frame,
    //    but the Scene viewport stays LOCKED to the independent Editor Scene Camera!
    await session.enterPlay();
    await session.tick(1 / 60);
    await session.tick(1 / 60);
    await session.tick(1 / 60);

    const playWorld = session.playApp?.world;
    expect(playWorld).toBeDefined();
    if (!playWorld) return;
    const playGameCam = playWorld.roots().find((e) => playWorld.get(e, SceneId) === "game-cam");
    expect(playGameCam).toBeDefined();
    const movedGameCamPos =
      playGameCam !== undefined ? playWorld.get(playGameCam, Transform)?.translation : undefined;
    expect(movedGameCamPos?.[0] ?? 0).toBeGreaterThan(8);

    const playViews = playWorld.resource(RenderViews);
    expect(playViews?.hasOverride("main")).toBe(true);
    const sceneViewDuringPlay = playViews?.views.find(
      (v) => v.window === "main" && v.path.id !== "icicle.ui",
    );
    expect(sceneViewDuringPlay?.transform[3]).toBeCloseTo(sceneCamPosBeforePlay[0] ?? 0, 3);
    expect(sceneViewDuringPlay?.transform[7]).toBeCloseTo(sceneCamPosBeforePlay[1] ?? 0, 3);
    expect(sceneViewDuringPlay?.transform[11]).toBeCloseTo(sceneCamPosBeforePlay[2] ?? 0, 3);

    // 2b. Free orbit, pan, zoom, and frame inside Scene viewport DURING Play Mode move ONLY sceneCamera
    //     without interfering with Play World's game-cam or Edit World!
    const playRotBefore = [...session.state.sceneCamera.rotation];
    await dragViewport(2, 2, -50, 25);
    expect(session.state.sceneCamera.rotation).not.toEqual(playRotBefore);
    const playPosAfterOrbit = [...session.state.sceneCamera.position];
    await dragViewport(1, 4, -30, 20);
    expect(session.state.sceneCamera.position).not.toEqual(playPosAfterOrbit);
    const playPosAfterPan = [...session.state.sceneCamera.position];
    const playVp = session.state.tree.findLayout("vp-camera-surface");
    if (playVp) {
      queue.push({
        kind: "wheel",
        window: "main",
        x: playVp.x + playVp.width / 2,
        y: playVp.y + playVp.height / 2,
        dx: 0,
        dy: -3,
        modifiers: 0,
      });
      await session.tick(1 / 60);
    }
    expect(session.state.sceneCamera.position).not.toEqual(playPosAfterPan);
    expect(worldHash(editWorld).hash).toBe(editHashBefore);
    const sceneCamPosAfterPlayNav = [...session.state.sceneCamera.position];

    // 3. Switch to the Game tab during Play: ViewOverride clears so the viewport follows the live Game camera!
    clickById("dock-tab-viewport-group-game");
    await session.tick(1 / 60);
    expect(playViews?.hasOverride("main")).toBe(false);
    const gameViewDuringPlay = playViews?.views.find(
      (v) => v.window === "main" && v.path.id !== "icicle.ui",
    );
    const liveGameCamPos =
      playGameCam !== undefined ? playWorld.get(playGameCam, Transform)?.translation : undefined;
    expect(gameViewDuringPlay?.transform[3]).toBeCloseTo(liveGameCamPos?.[0] ?? 0, 2);
    expect(gameViewDuringPlay?.transform[7]).toBeCloseTo(liveGameCamPos?.[1] ?? 0, 2);

    // 4. Switch back to Scene tab: immediately restores the independent Scene Camera right where left!
    clickById("dock-tab-viewport-group-viewport");
    await session.tick(1 / 60);
    expect(playViews?.hasOverride("main")).toBe(true);
    const sceneViewAgain = playViews?.views.find(
      (v) => v.window === "main" && v.path.id !== "icicle.ui",
    );
    expect(sceneViewAgain?.transform[3]).toBeCloseTo(sceneCamPosAfterPlayNav[0] ?? 0, 3);
    expect(sceneViewAgain?.transform[7]).toBeCloseTo(sceneCamPosAfterPlayNav[1] ?? 0, 3);

    // 5. Exit Play Mode: Edit App's RenderViews immediately adopts the updated Scene Camera pose moved during Play!
    await session.exitPlay();
    await session.tick(1 / 60);
    const editViewAfterStop = editViews?.views.find(
      (v) => v.window === "main" && v.path.id !== "icicle.ui",
    );
    expect(editViews?.hasOverride("main")).toBe(true);
    expect(editViewAfterStop?.transform[3]).toBeCloseTo(sceneCamPosAfterPlayNav[0] ?? 0, 3);
    expect(editViewAfterStop?.transform[7]).toBeCloseTo(sceneCamPosAfterPlayNav[1] ?? 0, 3);
    expect(editViewAfterStop?.transform[11]).toBeCloseTo(sceneCamPosAfterPlayNav[2] ?? 0, 3);
  } finally {
    await session.dispose();
  }
});

test("pure 2D orthographic project keeps its icicle.2d camera un-overridden in Scene view", async () => {
  const { host } = makeMockPresentationHost();
  const session = createPieEditorSession({
    plugins: [RenderPlugins],
    host,
    configure: { "icicle.render": { width: 640, height: 360 } },
    editor: { window: "main" },
  });
  try {
    await session.start();
    session.editApp.world.spawn([SceneId, "cam-2d"], ...camera2d({ height: 12 }), [
      Transform,
      { translation: [0, 0, 10] },
    ]);
    await session.tick(1 / 60);
    await session.tick(1 / 60);
    const views = session.editApp.world.resource(RenderViews);
    expect(views?.hasOverride("main")).toBe(false);
    const view2d = views?.views.find((v) => v.window === "main" && v.path.id === "icicle.2d");
    expect(view2d).toBeDefined();
    // Orthographic projection has projection[11] === 0 (not perspective -1).
    expect(view2d?.projection[11]).toBe(0);
  } finally {
    await session.dispose();
  }
});

test("Scene viewport supports direct 3D object click-picking and RMB+WASD/QE fly camera in BOTH Edit Mode and Play Mode", async () => {
  const queue: HostInputEvent[] = [];
  const { host: baseHost } = makeMockPresentationHost();
  const host: Host = {
    ...baseHost,
    input: { drain: () => queue.splice(0, queue.length) },
  };

  let playSpawned: Optional<Entity>;
  const spawnOnPlayPlugin = definePlugin({
    name: "pietest.spawn_pickable",
    register: [
      defineSystem({
        id: "pietest.spawnPickableStartup",
        on: Startup,
        params: { w: world() },
        run({ w }) {
          playSpawned = w.spawn(
            [SceneId, "play-spawned-box"],
            [MeshRenderer, { mesh: "icicle.mesh:missing" as never }],
            [Transform, { translation: [0, 0, 0], scale: [1.5, 1.5, 1.5] }],
          );
        },
      }),
    ],
  });

  const session = createPieEditorSession({
    plugins: [RenderPlugins, spawnOnPlayPlugin],
    host,
    configure: { "icicle.render": { width: 960, height: 540 } },
    editor: { window: "main" },
  });

  const clickAt = async (x: number, y: number) => {
    queue.push(
      {
        kind: "pointer",
        window: "main",
        phase: "move",
        pointerId: 1,
        x,
        y,
        button: -1,
        buttons: 0,
        modifiers: 0,
      },
      {
        kind: "pointer",
        window: "main",
        phase: "down",
        pointerId: 1,
        x,
        y,
        button: 0,
        buttons: 1,
        modifiers: 0,
      },
      {
        kind: "pointer",
        window: "main",
        phase: "up",
        pointerId: 1,
        x,
        y,
        button: 0,
        buttons: 0,
        modifiers: 0,
      },
    );
    await session.tick(1 / 60);
  };

  try {
    await session.start();
    const editWorld = session.editApp.world;
    editWorld.spawn([SceneId, "cam"], ...camera3d({ clearColor: [0.05, 0.07, 0.11, 1] }), [
      Transform,
      { translation: [0, 0, 6] },
    ]);
    const editBox = editWorld.spawn(
      [SceneId, "edit-box"],
      [MeshRenderer, { mesh: "icicle.mesh:missing" as never }],
      [Transform, { translation: [0, 0, 0], scale: [1.2, 1.2, 1.2] }],
    );
    await session.tick(1 / 60);
    await session.tick(1 / 60);

    const editHashBefore = worldHash(editWorld).hash;
    const vp = session.state.tree.findLayout("vp-camera-surface");
    expect(vp).toBeDefined();
    if (!vp) return;
    const cx = vp.x + vp.width / 2;
    const cy = vp.y + vp.height / 2;

    // 1. Edit Mode: single-clicking center of Scene viewport ray-picks `editBox`!
    expect(session.state.selectedEntity).toBeNull();
    await clickAt(cx, cy);
    expect(session.state.selectedEntity).toBe(editBox);

    // 1b. Edit Mode Gizmo Move drag is undoable cleanly via Ctrl+Z / undo stack!
    const editXHandle = session.state.tree.findLayout("gizmo-axis-x");
    expect(editXHandle).toBeDefined();
    if (editXHandle) {
      const gx = editXHandle.x + editXHandle.width / 2;
      const gy = editXHandle.y + editXHandle.height / 2;
      queue.push(
        {
          kind: "pointer",
          window: "main",
          phase: "down",
          pointerId: 1,
          x: gx,
          y: gy,
          button: 0,
          buttons: 1,
          modifiers: 0,
        },
        {
          kind: "pointer",
          window: "main",
          phase: "move",
          pointerId: 1,
          x: gx + 40,
          y: gy,
          button: -1,
          buttons: 1,
          modifiers: 0,
        },
        {
          kind: "pointer",
          window: "main",
          phase: "up",
          pointerId: 1,
          x: gx + 40,
          y: gy,
          button: 0,
          buttons: 0,
          modifiers: 0,
        },
      );
      await session.tick(1 / 60);
    }
    expect(editWorld.get(editBox, Transform)?.translation[0] ?? 0).toBeGreaterThan(0.2);
    expect(session.state.undo.undo()).toBe(true);
    expect(editWorld.get(editBox, Transform)?.translation[0] ?? 99).toBeCloseTo(0, 4);

    // 1c. Parented child under +90-deg Y-rotated parent: dragging World +X arrow translates local +Z!
    const sin45 = Math.sin(Math.PI / 4);
    const rotParent = editWorld.spawn([
      Transform,
      { translation: [0, 0, 0], rotation: [0, sin45, 0, sin45] },
    ]);
    const rotChild = editWorld.spawn(
      [ChildOf, { parent: rotParent }],
      [Transform, { translation: [0, 0, 0] }],
    );
    session.state.selectedEntity = rotChild;
    session.state.dirty = true;
    await session.tick(1 / 60);
    const childXHandle = session.state.tree.findLayout("gizmo-axis-x");
    expect(childXHandle).toBeDefined();
    if (childXHandle) {
      const gx = childXHandle.x + childXHandle.width / 2;
      const gy = childXHandle.y + childXHandle.height / 2;
      queue.push(
        {
          kind: "pointer",
          window: "main",
          phase: "down",
          pointerId: 1,
          x: gx,
          y: gy,
          button: 0,
          buttons: 1,
          modifiers: 0,
        },
        {
          kind: "pointer",
          window: "main",
          phase: "move",
          pointerId: 1,
          x: gx + 35,
          y: gy,
          button: -1,
          buttons: 1,
          modifiers: 0,
        },
        {
          kind: "pointer",
          window: "main",
          phase: "up",
          pointerId: 1,
          x: gx + 35,
          y: gy,
          button: 0,
          buttons: 0,
          modifiers: 0,
        },
      );
      await session.tick(1 / 60);
    }
    const childLocalAfter = editWorld.get(rotChild, Transform)?.translation;
    const childWorldAfter = worldMatrixOfEntity(editWorld, rotChild);
    // Parent rotated +90 deg around +Y maps local +Z -> world +X, so dragging World +X moves local +Z & world +X!
    expect(Math.abs(childLocalAfter?.[0] ?? 99)).toBeLessThan(0.05);
    expect(childLocalAfter?.[2] ?? 0).toBeGreaterThan(0.2);
    expect(childWorldAfter?.[3] ?? 0).toBeGreaterThan(0.2);
    expect(Math.abs(childWorldAfter?.[11] ?? 99)).toBeLessThan(0.05);
    editWorld.despawn(rotChild);
    editWorld.despawn(rotParent);
    session.state.selectedEntity = editBox;
    session.state.dirty = true;
    await session.tick(1 / 60);

    // Clicking empty top-left sky inside viewport deselects cleanly.
    await clickAt(vp.x + 60, vp.y + 40);
    expect(session.state.selectedEntity).toBeNull();
    expect(worldHash(editWorld).hash).toBe(editHashBefore);

    // 2. Enter Play Mode: Startup spawns `play-spawned-box` at origin (larger than editBox, closer front face!).
    await session.enterPlay();
    await session.tick(1 / 60);
    expect(playSpawned).toBeDefined();
    const playWorld = session.playApp?.world;
    expect(playWorld).toBeDefined();
    const playCam = playWorld?.roots().find((e) => playWorld.get(e, SceneId) === "cam");
    const playCamInitialPos =
      playCam !== undefined ? [...(playWorld?.get(playCam, Transform)?.translation ?? [])] : [];

    // Clicking center of Scene viewport DURING Play Mode directly picks the Play-spawned 3D entity!
    await clickAt(cx, cy);
    expect(session.state.selectedEntity).toBe(playSpawned);

    // 2b. Dragging Move Gizmo DURING Play Mode mutates Play World live (discarded cleanly on Stop!).
    const playXHandle = session.state.tree.findLayout("gizmo-axis-x");
    expect(playXHandle).toBeDefined();
    if (playXHandle) {
      const gx = playXHandle.x + playXHandle.width / 2;
      const gy = playXHandle.y + playXHandle.height / 2;
      queue.push(
        {
          kind: "pointer",
          window: "main",
          phase: "down",
          pointerId: 1,
          x: gx,
          y: gy,
          button: 0,
          buttons: 1,
          modifiers: 0,
        },
        {
          kind: "pointer",
          window: "main",
          phase: "move",
          pointerId: 1,
          x: gx + 40,
          y: gy,
          button: -1,
          buttons: 1,
          modifiers: 0,
        },
        {
          kind: "pointer",
          window: "main",
          phase: "up",
          pointerId: 1,
          x: gx + 40,
          y: gy,
          button: 0,
          buttons: 0,
          modifiers: 0,
        },
      );
      await session.tick(1 / 60);
    }
    if (playSpawned !== undefined) {
      expect(playWorld?.get(playSpawned, Transform)?.translation[0] ?? 0).toBeGreaterThan(0.2);
    }

    // 3. RMB + Shift + W/E Fly Camera + mouse look DURING Play Mode moves faster AND rotates view
    //    (Shift must NOT hijack RMB look into pan!), without switching gizmo tool or touching Play World camera!
    session.state.sceneTool = "rotate";
    session.state.gizmoMode = "rotate";
    const camPosBeforeFly = [...session.state.sceneCamera.position];
    const camRotBeforeFly = [...session.state.sceneCamera.rotation];
    queue.push(
      {
        kind: "pointer",
        window: "main",
        phase: "down",
        pointerId: 1,
        x: cx,
        y: cy,
        button: 2,
        buttons: 2,
        modifiers: 1,
      },
      {
        kind: "pointer",
        window: "main",
        phase: "move",
        pointerId: 1,
        x: cx + 40,
        y: cy - 12,
        button: -1,
        buttons: 2,
        modifiers: 1,
      },
      {
        kind: "key",
        window: "main",
        phase: "down",
        code: "ShiftLeft",
        key: "Shift",
        repeat: false,
        modifiers: 1,
      },
      {
        kind: "key",
        window: "main",
        phase: "down",
        code: "KeyW",
        key: "w",
        repeat: false,
        modifiers: 1,
      },
      {
        kind: "key",
        window: "main",
        phase: "down",
        code: "KeyE",
        key: "e",
        repeat: false,
        modifiers: 1,
      },
    );
    await session.tick(1 / 60);
    await session.tick(1 / 60);
    await session.tick(1 / 60);
    expect(session.state.sceneFlyActive).toBe(true);
    // Tool must NOT have switched while flying, and RMB+Shift mouse move steered rotation!
    expect(session.state.sceneTool).toBe("rotate");
    expect(session.state.sceneCamera.rotation).not.toEqual(camRotBeforeFly);
    expect(session.state.sceneCamera.position[2]).toBeLessThan((camPosBeforeFly[2] ?? 6) - 0.25);
    expect(session.state.sceneCamera.position[1]).toBeGreaterThan((camPosBeforeFly[1] ?? 0) + 0.25);
    // Play World's game camera entity is completely untouched!
    if (playCam !== undefined) {
      expect(playWorld?.get(playCam, Transform)?.translation).toEqual(playCamInitialPos);
    }

    // 4. Exiting Play Mode while flying cleanly clears sceneFlyActive, discards Play gizmo edits,
    //    and leaves Edit World bit-for-bit identical!
    await session.exitPlay();
    expect(session.state.sceneFlyActive).toBe(false);
    expect(worldHash(editWorld).hash).toBe(editHashBefore);
  } finally {
    await session.dispose();
  }
});
