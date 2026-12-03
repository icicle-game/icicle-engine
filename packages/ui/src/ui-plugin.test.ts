import {
  createApp,
  createHostInputQueue,
  createInputActions,
  createInputFrame,
  createInputState,
  createInspectionClient,
  type HostInput,
  type HostInputEvent,
  InputPlugin,
  InspectionPlugin,
  type Nullable,
  type Optional,
  type PresentationTarget,
  serveInspection,
  type World,
} from "@icicle-engine/core";
import { RenderPlugin, RenderViews } from "@icicle-engine/render";
import { describe, expect, onTestFinished, test } from "vitest";
import type { GlyphAtlas } from "./text/glyph-atlas.ts";
import { UiPlugin, UiRuntime, UiRuntimeState } from "./ui-plugin.ts";
import type { UiSurface } from "./ui-surface.ts";
import { type UiNode, UiTree } from "./ui-tree.ts";

const atlas = { engine: { onFacesChanged: () => () => {} } } as unknown as GlyphAtlas;

describe("the UI frame clock", () => {
  test("follows Step time while Steps move it, and the Host clock while they do not", () => {
    let now = 1000;
    const runtime = new UiRuntimeState({ atlas, now: () => now });
    runtime.tick(5);
    now += 500;
    runtime.tick(5 + 1 / 60);
    expect(runtime.time).toBeCloseTo(1 / 60, 9);
    // An Edit Mode Step or a Redraw leaves Time where it was.
    now += 50;
    runtime.tick(5 + 1 / 60);
    expect(runtime.time).toBeCloseTo(1 / 60 + 0.05, 9);
  });

  test("without a Host clock a frame that Time does not move has no time, so transitions land", () => {
    const runtime = new UiRuntimeState({ atlas });
    runtime.tick(0);
    runtime.tick(0.5);
    expect(runtime.time).toBeCloseTo(0.5, 9);
    runtime.tick(0.5);
    expect(runtime.time).toBeUndefined();
  });
});

describe("the scale of a Window's UI", () => {
  const button: UiNode = {
    key: "button",
    interactive: true,
    style: { position: "absolute", left: 50, top: 50, width: 20, height: 20 },
  };
  function setup(target: { scaleFactor?: Optional<number> }, uiScale?: number) {
    const presentationTargets = new Map([["main", target as PresentationTarget]]);
    const runtime = new UiRuntimeState({ atlas, presentationTargets });
    const tree = new UiTree({ key: "root", children: [button] }, 200, 200, uiScale);
    tree.layout();
    const surface = runtime.setWindowUi("main", tree);
    const hovers = (x: number, y: number) => {
      runtime.queueInput([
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
      ]);
      runtime.drainHostInput();
      return surface.state.hoveredId !== null;
    };
    return { tree, hovers };
  }

  test("is the system's times its own, and follows the system's", () => {
    const target = { scaleFactor: 2 };
    const { tree, hovers } = setup(target, 1.5);
    expect([hovers(180, 180), tree.scale]).toEqual([true, 3]);
    target.scaleFactor = 1;
    expect([hovers(180, 180), tree.scale]).toEqual([false, 1.5]);
    tree.setScale(1);
    expect([hovers(60, 60), tree.scale]).toEqual([true, 1]);
  });

  test("is its own in a Window of fewer pixels than the system shows it at, or of no known scale", () => {
    for (const target of [{ scaleFactor: 0.5 }, {}]) {
      const { tree, hovers } = setup(target, 1.5);
      expect([hovers(90, 90), tree.scale]).toEqual([true, 1.5]);
    }
  });
});

describe("UI on a world panel", () => {
  /** Looks along -Z with an orthographic 200 x 200 px view of 2 m, so 1 m of panel is 100 px. */
  const view = {
    window: "main",
    viewport: [0, 0, 200, 200],
    projection: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1],
    transform: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 5],
    path: { id: "3d" },
  };
  const world = {
    resource: (r: unknown) => (r === RenderViews ? { views: [view] } : undefined),
  } as unknown as World;

  const pointer = (
    phase: "down" | "move" | "up" | "cancel",
    x: number,
    buttons = 0,
  ): HostInputEvent => ({
    kind: "pointer",
    window: "main",
    phase,
    pointerId: 1,
    x,
    y: 100,
    button: phase === "move" ? -1 : 0,
    buttons,
    modifiers: 0,
  });

  /** A 1 m panel with a button filling it, centred `x` metres from the view's middle. */
  function setup(
    panels: readonly number[],
    hud?: UiNode,
    hostInput?: HostInput,
    more: UiNode = {},
  ) {
    const log: string[] = [];
    const runtime = new UiRuntimeState({ atlas, world, hostInput });
    panels.forEach((x, i) => {
      const tree = new UiTree(
        {
          key: "root",
          interactive: true,
          style: { width: 100, height: 100, cursor: "pointer" },
          ...more,
          onPointerEnter: () => log.push(`${i} enter`),
          onPointerLeave: () => log.push(`${i} leave`),
          onDrag: (e) => log.push(`${i} drag ${e.dx}`),
          onPointerUp: () => log.push(`${i} up`),
          onClick: () => log.push(`${i} click`),
        },
        100,
        100,
      );
      tree.layout();
      runtime.setImageUi(i, tree);
      runtime.registerWorldSurface(`panel-${i}`, {
        image: i,
        transform: [1, 0, 0, x, 0, 1, 0, 0, 0, 0, 1, 0],
        width: 1,
        height: 1,
      });
    });
    if (hud) {
      const tree = new UiTree(hud, 200, 200);
      tree.layout();
      runtime.setWindowUi("main", tree);
    }
    const send = (...events: HostInputEvent[]) => {
      log.length = 0;
      runtime.queueInput(events);
      runtime.drainHostInput();
      return [...log];
    };
    return { send, runtime };
  }

  test("a ray that misses the panel leaves it", () => {
    const { send, runtime } = setup([0]);
    expect(send(pointer("move", 100))).toEqual(["0 enter"]);
    expect(send(pointer("move", 10))).toEqual(["0 leave"]);
    expect(runtime.imageSurface(0)?.state.hovered.size).toBe(0);
    expect(send(pointer("move", 5))).toEqual([]);
  });

  test("a ray that moves on to another panel, or to the HUD, leaves the panel it was on", () => {
    const hud: UiNode = {
      key: "hud",
      style: { width: 200, height: 200 },
      children: [{ key: "bar", style: { width: 20, height: 200, background: [0, 0, 0, 1] } }],
    };
    const { send } = setup([-0.5, 0.5], hud);
    expect(send(pointer("move", 80))).toEqual(["0 enter"]);
    expect(send(pointer("move", 120))).toEqual(["0 leave", "1 enter"]);
    expect(send(pointer("move", 80))).toEqual(["1 leave", "0 enter"]);
    expect(send(pointer("move", 10))).toEqual(["0 leave"]);
  });

  test("a gesture waits while the pointer is off its panel and ends, without a click, where it is let go", () => {
    const { send, runtime } = setup([-0.5, 0.5]);
    expect(send(pointer("down", 80, 1), pointer("move", 90, 1))).toEqual(["0 enter", "0 drag 10"]);
    // Over the other panel, which the button was not pressed on.
    expect(send(pointer("move", 120, 1))).toEqual([]);
    expect(send(pointer("move", 70, 1))).toEqual(["0 drag -20"]);
    expect(send(pointer("move", 120, 1), pointer("up", 120))).toEqual([
      "0 up",
      "0 leave",
      "1 enter",
    ]);
    expect(runtime.imageSurface(0)?.holdsPointer).toBe(false);
    expect(send(pointer("move", 80))).toEqual(["1 leave", "0 enter"]);
  });

  const bar = (style: UiNode["style"]): UiNode => ({
    key: "hud",
    style: { width: 200, height: 200 },
    children: [
      {
        key: "bar",
        interactive: true,
        style: { width: 20, height: 200, background: [0, 0, 0, 1], ...style },
      },
    ],
  });

  test("its Window shows the cursor of what the pointer is on", () => {
    const host = createHostInputQueue();
    const { send } = setup([0], bar({ cursor: "text" }), host);
    const cursors = [100, 10, 100, 45, 10].map((x) => {
      send(pointer("move", x));
      return host.cursors.get("main");
    });
    expect(cursors).toEqual(["pointer", "text", "pointer", "default", "text"]);
    expect([...host.cursors.keys()]).toEqual(["main"]);
  });

  test("taking the panel's UI away takes its cursor and IME along", () => {
    const host = createHostInputQueue();
    const { send, runtime } = setup([0], undefined, host, { textInput: { value: "" } });
    send(pointer("down", 100, 1), pointer("up", 100));
    expect([host.cursors.get("main"), host.imeStates.get("main")]).toEqual([
      "pointer",
      expect.anything(),
    ]);
    runtime.removeImageUi(0);
    runtime.drainHostInput();
    expect([host.cursors.get("main"), host.imeStates.get("main")]).toEqual(["default", null]);
  });

  test("the pointer lock a panel's gesture asks for is its Window's", () => {
    const host = createHostInputQueue();
    const { send } = setup([0], undefined, host, {
      onPointerDown: (e) => e.capture({ pointerLock: true }),
    });
    send(pointer("down", 100, 1));
    expect([...host.pointerLocks]).toEqual([["main", true]]);
    send(pointer("up", 100));
    expect([...host.pointerLocks]).toEqual([["main", false]]);
  });

  test("its IME candidate box is where its Window shows the field, and follows the panel", () => {
    const host = createHostInputQueue();
    const { send, runtime } = setup([0.25], undefined, host, { textInput: { value: "" } });
    send(pointer("down", 125, 1), pointer("up", 125));
    const rect = () => host.imeStates.get("main")?.rect.map((n) => Math.round(n));
    // 100 px of the panel's UI show as 100 px of the Window, from (75, 50).
    expect(rect()).toEqual([75, 50, 100, 100]);
    expect([...host.imeStates.keys()]).toEqual(["main"]);
    runtime.registerWorldSurface("panel-0", {
      image: 0,
      transform: [1, 0, 0, 0, 0, 1, 0, 0.5, 0, 0, 1, 0],
      width: 0.5,
      height: 0.5,
    });
    runtime.drainHostInput();
    expect(rect()).toEqual([75, 25, 50, 50]);
    // 5 m away in perspective, a fifth as large and as far from the middle.
    const { projection } = view;
    onTestFinished(() => {
      view.projection = projection;
    });
    view.projection = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, -1, 0, 0, 0.1, 0];
    runtime.drainHostInput();
    expect(rect()).toEqual([95, 85, 10, 10]);
  });

  test("a field of the HUD takes the IME from a panel's after ending its composition, and gives it back", () => {
    const host = createHostInputQueue();
    const asked: Nullable<string>[] = [];
    const input: HostInput = {
      ...host,
      setImeState: (_, state) => asked.push(state && `${state.rect[0]}`),
    };
    const hud = bar({ cursor: "text" });
    const field = { ...hud, children: [{ ...hud.children?.[0], textInput: { value: "" } }] };
    const { send, runtime } = setup([0], field, input, { textInput: { value: "" } });
    send(pointer("down", 100, 1), pointer("up", 100));
    expect(asked.at(-1)).toBe("50");
    asked.length = 0;
    send(pointer("down", 10, 1), pointer("up", 10));
    expect(asked.slice(0, 2)).toEqual([null, "0"]);
    runtime.windowSurface("main")?.focus(null);
    runtime.drainHostInput();
    expect(asked.slice(-2)).toEqual([null, "50"]);
  });

  test("a press on a focused field asks for the IME again, which the page may have moved off", () => {
    const host = createHostInputQueue();
    let asked = 0;
    const input: HostInput = { ...host, setImeState: () => asked++ };
    const { send } = setup([0], undefined, input, { textInput: { value: "" } });
    send(pointer("down", 100, 1), pointer("up", 100));
    const before = asked;
    send();
    expect(asked).toBe(before);
    send(pointer("down", 100, 1), pointer("up", 100));
    expect(asked).toBeGreaterThan(before);
  });

  const key = (key: string, phase: "down" | "up" = "down", code = key): HostInputEvent => ({
    kind: "key",
    window: "main",
    phase,
    key,
    code,
    modifiers: 0,
    repeat: false,
  });
  const type = (text: string): HostInputEvent[] => [
    key(text),
    { kind: "text", window: "main", text },
    key(text, "up"),
  ];
  const press = (x: number) => [pointer("down", x, 1), pointer("up", x)];

  test("what is typed and composed goes to the panel that took the focus last, and no other", () => {
    const { send, runtime } = setup([-0.5, 0.5], undefined, undefined, {
      textInput: { value: "" },
    });
    const shown = () =>
      [0, 1].map((i) => {
        const surface = runtime.imageSurface(i);
        const field = surface?.tree.findLayout("root");
        return field && surface?.displayTextFor(field);
      });
    send(...press(80), ...press(120), ...type("a"));
    expect(shown()).toEqual(["", "a"]);
    send(...press(80), ...type("b"), key("Backspace"), key("Backspace", "up"), ...type("c"));
    expect(shown()).toEqual(["c", "a"]);
    send({ kind: "ime", window: "main", phase: "commit", text: "\u4f60" });
    expect(shown()).toEqual(["c\u4f60", "a"]);
    // A key held across the change of focus is let go where it was pressed.
    send(key("Shift"), ...press(120), key("Shift", "up"));
    expect([0, 1].map((i) => runtime.imageSurface(i)?.state.pressedKeys.size)).toEqual([0, 0]);
  });

  describe("a key with the focus on a panel", () => {
    /** A panel's text field with the focus, below a HUD whose Shortcuts are logged. */
    function typing() {
      const { send, runtime } = setup(
        [-0.5],
        {
          key: "hud",
          children: [
            { key: "button", role: "button", interactive: true, focusable: true, onKeyDown() {} },
          ],
        },
        undefined,
        { textInput: { value: "" }, onKeyDown: (e) => void (e.key === "F3" && e.stop()) },
      );
      const hud = runtime.windowSurface("main") as UiSurface;
      const ran: string[] = [];
      hud.keyRouting = { global: (chord) => ran.push(chord) > 0 };
      send(...press(80));
      return { send, hud, ran, panel: runtime.imageSurface(0) as UiSurface };
    }

    test("is the panel's first: what is typed runs no Shortcut of the HUD and Tab keeps out of it", () => {
      const { send, hud, ran, panel } = typing();
      send(...type("a"), key("F3"), key("F3", "up"), key("Tab"), key("Tab", "up"));
      expect(ran).toEqual([]);
      expect(hud.state.focusedId).toBe(null);
      const field = panel.tree.findLayout("root");
      expect(field && panel.displayTextFor(field)).toBe("a");
      send(key("F2"), key("F2", "up"));
      expect(ran).toEqual(["F2"]);
    });

    test("is the HUD's first while the HUD has the focus too", () => {
      const { send, hud, ran } = typing();
      hud.focus("hud/button");
      send(key("F3"));
      expect(ran).toEqual(["F3"]);
    });

    test("keeps Alt let go after it from being the Shortcut Alt of the HUD, as one the HUD uses does of the panel", () => {
      const { send, hud, ran, panel } = typing();
      const alt = (phase: "down" | "up") => key("Alt", phase, "AltLeft");
      hud.keyRouting = { global: (chord) => chord === "Alt" && ran.push(chord) > 0 };
      send(alt("down"), ...type("a"), alt("up"));
      expect(ran).toEqual([]);
      send(alt("down"), alt("up"));
      expect(ran).toEqual(["Alt"]);

      const onPanel: string[] = [];
      panel.keyRouting = { global: (chord) => chord === "Alt" && onPanel.push(chord) > 0 };
      hud.focus("hud/button");
      hud.keyRouting = { global: (chord) => chord === "F2" };
      send(alt("down"), key("F2"), key("F2", "up"), alt("up"));
      expect(onPanel).toEqual([]);
      expect([hud, panel].map((s) => s.state.pressedKeys.size)).toEqual([0, 0]);
    });
  });

  test("a button that takes the focus on one panel takes the keyboard and IME from another's field", () => {
    const host = createHostInputQueue();
    const { send, runtime } = setup([-0.5, 0.5], undefined, host, { textInput: { value: "" } });
    const tree = new UiTree(
      { key: "button", role: "button", interactive: true, style: { width: 100, height: 100 } },
      100,
      100,
    );
    tree.layout();
    runtime.setImageUi(1, tree);
    send(...press(80));
    expect(host.imeStates.get("main")).not.toBeNull();
    send(...press(120), ...type("a"));
    expect(host.imeStates.get("main")).toBeNull();
    const surface = runtime.imageSurface(0);
    const field = surface?.tree.findLayout("root");
    expect(field && surface?.displayTextFor(field)).toBe("");
  });

  test("files dropped on a panel reach what is under them, not the panel with the focus", () => {
    const dropped: string[] = [];
    const { send, runtime } = setup([-0.5, 0.5], undefined, undefined, {
      textInput: { value: "" },
    });
    const tree = new UiTree(
      {
        key: "target",
        style: { width: 100, height: 100 },
        drop: {
          accept: () => "copy",
          onDrop: (payload) => dropped.push(payload.label ?? ""),
        },
      },
      100,
      100,
    );
    tree.layout();
    runtime.setImageUi(1, tree);
    send(...press(80), { kind: "drop", window: "main", x: 120, y: 100, paths: ["a.png"] });
    expect(dropped).toEqual(["a.png"]);
  });

  test("the window losing focus ends a panel's gesture", () => {
    const { send, runtime } = setup([0]);
    send(pointer("down", 100, 1));
    expect(runtime.imageSurface(0)?.holdsPointer).toBe(true);
    expect(send({ kind: "focus", window: "main", focused: false })).toEqual(["0 up"]);
  });
});

describe("UiPlugin + InputPlugin coexistence via InputFrame", () => {
  test("UiPlugin and InputPlugin share one HostInput drain with deterministic First order", () => {
    const app = createApp({
      plugins: [UiPlugin, InputPlugin],
      ambiguity: "error",
    });
    const first = app.scheduleReport().schedules.find((s) => s.id === "icicle.first");
    const ids = first?.systems.map((s) => s.id) ?? [];
    expect(ids.indexOf("icicle.input.drain")).toBeGreaterThanOrEqual(0);
    expect(ids.indexOf("icicle.input.drain")).toBeLessThan(ids.indexOf("icicle.ui.input"));
    expect(ids.indexOf("icicle.ui.input")).toBeLessThan(ids.indexOf("icicle.input.step"));
  });

  test("HUD button clicks are consumed by UI while unconsumed keys reach InputState", () => {
    const host = createHostInputQueue();
    const frame = createInputFrame(host);
    const runtime = new UiRuntimeState({ atlas, hostInput: host, inputFrame: frame });
    let clicked = 0;
    const tree = new UiTree(
      {
        key: "root",
        style: { width: 200, height: 200 },
        children: [
          {
            key: "btn",
            interactive: true,
            onClick: () => {
              clicked++;
            },
            style: { position: "absolute", left: 10, top: 10, width: 60, height: 30 },
          },
        ],
      },
      200,
      200,
    );
    tree.layout();
    runtime.setWindowUi("main", tree);

    const actions = createInputActions({
      actions: {
        fire: [{ kind: "mouseButton", button: 0 }],
        jump: [{ kind: "key", code: "Space" }],
      },
    });
    const input = createInputState();

    // Push a click on the HUD button AND a Space keypress in the same Step.
    host.push(
      {
        kind: "pointer",
        window: "main",
        phase: "down",
        pointerId: 1,
        x: 20,
        y: 20,
        button: 0,
        buttons: 1,
        modifiers: 0,
      },
      {
        kind: "pointer",
        window: "main",
        phase: "up",
        pointerId: 1,
        x: 20,
        y: 20,
        button: 0,
        buttons: 0,
        modifiers: 0,
      },
      {
        kind: "key",
        window: "main",
        phase: "down",
        code: "Space",
        key: " ",
        repeat: false,
        modifiers: 0,
      },
    );

    frame.step();
    runtime.drainHostInput(frame);
    input.step(frame, actions);

    // HUD button received the click, gameplay fire was NOT triggered, and Space reached gameplay!
    expect(clicked).toBe(1);
    expect(input.isMouseJustPressed(0)).toBe(false);
    expect(input.isPressed("fire")).toBe(false);
    expect(input.isPressed("jump")).toBe(true);
  });

  test("ui.surfaces, ui.tree, and input.send let Agents inspect and drive Game App GPU UI", async () => {
    const app = createApp({ plugins: [InspectionPlugin, RenderPlugin, UiPlugin] });
    await app.start();
    const runtime = app.world.resource(UiRuntime) as UiRuntime;
    let clicks = 0;
    const hudTree = new UiTree(
      {
        key: "hud",
        style: { width: 320, height: 200 },
        children: [
          {
            key: "start-btn",
            role: "button",
            name: "Start Game",
            interactive: true,
            style: { width: 120, height: 40 },
            onClick: () => {
              clicks++;
            },
          },
        ],
      },
      320,
      200,
    );
    const panelTree = new UiTree(
      {
        key: "terminal",
        role: "group",
        name: "Wall Console",
        style: { width: 200, height: 100 },
      },
      200,
      100,
    );
    runtime.setWindowUi("main", hudTree);
    runtime.setImageUi(2, panelTree);
    runtime.registerWorldSurface("wall", { image: 2, width: 2, height: 1 });

    const client = createInspectionClient(serveInspection(app));
    const surfaces = await client.call("ui.surfaces");
    expect(surfaces.windows).toHaveLength(1);
    expect(surfaces.windows[0]?.id).toBe("main");
    expect(surfaces.images).toHaveLength(1);
    expect(surfaces.images[0]?.image).toBe(2);
    expect(surfaces.worldPanels).toEqual([
      { id: "wall", image: 2, window: "main", width: 2, height: 1 },
    ]);

    const mainTree = await client.call("ui.tree", {});
    expect(mainTree.surface).toBe("main");
    const btn = mainTree.nodes[0];
    expect(btn).toMatchObject({ id: "hud/start-btn", role: "button", name: "Start Game" });

    const imageTree = await client.call("ui.tree", { image: 2 });
    expect(imageTree.surface).toBe("image:2");
    expect(imageTree.nodes[0]).toMatchObject({ id: "terminal", name: "Wall Console" });

    // Agent clicks the discovered button rect via input.send!
    const cx = (btn?.rect.x ?? 0) + (btn?.rect.width ?? 0) / 2;
    const cy = (btn?.rect.y ?? 0) + (btn?.rect.height ?? 0) / 2;
    await client.call("input.send", {
      events: [
        { kind: "pointer", phase: "down", x: cx, y: cy },
        { kind: "pointer", phase: "up", x: cx, y: cy },
      ],
    });
    app.step(1 / 60);
    expect(clicks).toBe(1);

    await app.dispose();
  });
});
