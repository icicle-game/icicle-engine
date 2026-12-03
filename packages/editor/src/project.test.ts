import type { JsonObject, Optional } from "@icicle-engine/core";
import type { LaidOutUiNode } from "@icicle-engine/ui";
import { expect, test } from "vitest";
import { projectsEditor } from "./projects.fixture.ts";
import type { EditorUiNode } from "./protocol.ts";
import { size } from "./shell.fixture.ts";
import { middleEllipsis } from "./start-screen.ts";

const names = (nodes: readonly EditorUiNode[], role: string) =>
  nodes.filter((n) => n.role === role).map((n) => n.name);
const hoursAgo = (h: number) => new Date(Date.now() - h * 3_600_000).toISOString();
const storedPaths = (held: Map<string, JsonObject>) =>
  ((held.get("recent")?.projects ?? []) as { path: string }[]).map((p) => p.path);
/** The rows of Recent Projects, by name, in order. */
const rows = (nodes: readonly EditorUiNode[]) =>
  nodes.filter((n) => n.role === "button" && /\/recent\/row-\d+$/.test(n.id)).map((n) => n.name);

test("without a Project the window is the Start Screen: the header keeps the Main Menu, icicle, the Palette entry, Theme and Settings; New Project, Recent Projects and Open… show, with no recent projects yet", async () => {
  const { nodes, state, tree } = await projectsEditor();
  const all = await nodes();
  const buttons = names(all, "button");
  expect(buttons).toEqual(
    expect.arrayContaining(["Main Menu", "Search commands", "Change Theme…", "Settings"]),
  );
  for (const gone of ["Play", "Pause", "Step", "Default"]) expect(buttons).not.toContain(gone);
  expect(names(all, "group")).toEqual(
    expect.arrayContaining(["icicle", "New Project", "Recent Projects", "No recent projects."]),
  );
  expect(buttons).toEqual(expect.arrayContaining(["3D", "2D", "Browse…", "Create", "Open…"]));
  expect(tree.findKey("dock")).toBeUndefined();
  expect(tree.findKey("status")).toBeUndefined();
  expect(await state()).toMatchObject({ project: null, scene: null, recentProjects: [] });
});

test("the Start Screen has no Scene open, so Ctrl+N creates no Entity there; a Project's Scene takes it", async () => {
  const { key, state, run, frames } = await projectsEditor();
  await key("n", 2);
  expect((await state()).toasts).toEqual([]);
  expect((await state()).undo.canUndo).toBe(false);
  await run("project.open", { path: "/work/my-game" });
  await frames();
  await key("n", 2);
  expect((await state()).undo).toMatchObject({ canUndo: true, undoLabel: "Create Empty Entity" });
});

test("New Project lists the templates, 3D and 2D first, each a row with an icon, its name and a one-line hint", async () => {
  const { nodes } = await projectsEditor();
  const all = await nodes();
  const templates = all.filter((n) => n.role === "button" && /\/templates\/[^/]+$/.test(n.id));
  expect(templates.map((n) => n.name)).toEqual([
    "3D",
    "2D",
    "Virtual Geometry",
    "Real-Time GI",
    "Particles & VFX",
    "Showcase",
    "Crowd",
    "Orrery",
    "Swarm",
    "Physics Pile",
  ]);
  for (const row of templates) {
    expect(row.rect, row.name).toMatchObject({ x: 360, width: 320, height: 44 });
    const texts = (row.children ?? []).map((n) => n.name).filter(Boolean);
    expect(texts, row.name).toHaveLength(2);
  }
  expect(templates.map((n) => n.rect.y)).toEqual(
    templates.map((_, i) => (templates[0]?.rect.y ?? 0) + i * 48),
  );
});

test("in a window too short for them the templates scroll, above a form that shows whole", async () => {
  const { find, frames, tree } = await projectsEditor();
  tree.setViewport(960, 540);
  await frames();
  const create = (await find("button", "Create")).rect;
  const first = (await find("button", "3D")).rect;
  expect(create.y + create.height).toBeLessThanOrEqual(540 - size.island.gap - 8);
  expect((await find("textbox", "Name")).rect.y).toBeGreaterThan(first.y + 4 * 48);
  const last = await find("button", "Physics Pile");
  tree.scrollIntoView(last.id);
  await frames(30);
  const shown = (await find("button", "Physics Pile")).rect;
  expect(shown.y + shown.height).toBeLessThanOrEqual((await find("textbox", "Name")).rect.y);
  expect((await find("button", "Create")).rect).toEqual(create);
});

test("Tab brings a template that scrolled away into view", async () => {
  const { find, frames, tree, key } = await projectsEditor();
  tree.setViewport(960, 540);
  await frames();
  const last = async () => find("button", "Physics Pile");
  for (let i = 0; i < 40 && !(await last()).states?.includes("focused"); i++) await key("Tab");
  await frames(30);
  const { states, rect } = await last();
  expect(states).toContain("focused");
  expect(rect.y + rect.height).toBeLessThanOrEqual((await find("textbox", "Name")).rect.y);
});

test("in a window too short for them the recent Projects keep their height and scroll", async () => {
  const projects = Array.from({ length: 12 }, (_, i) => ({
    path: `/work/p${i}`,
    opened: hoursAgo(i + 1),
  }));
  const { find, frames, tree } = await projectsEditor({}, {}, { recent: { projects } });
  const tall = (await find("button", "p0")).rect;
  tree.setViewport(960, 540);
  await frames();
  const short = (await find("button", "p0")).rect;
  expect([short.width, short.height]).toEqual([tall.width, 40]);
  const last = await find("button", "p11");
  tree.scrollIntoView(last.id);
  await frames(30);
  const shown = (await find("button", "p11")).rect;
  expect(shown.height).toBe(40);
  expect(shown.y + shown.height).toBeLessThanOrEqual(540 - size.island.gap);
});

test("the Start Screen's columns are 880 wide in all, centered, 96 below the header", async () => {
  const { find } = await projectsEditor();
  const card = (await find("button", "3D")).rect;
  expect(card).toMatchObject({ x: 360, width: 320, height: 44 });
  expect((await find("button", "Open…")).rect.x + (await find("button", "Open…")).rect.width).toBe(
    1244,
  );
  expect((await find("textbox", "Name")).rect).toMatchObject({ height: 24 });
});

test("project.open opens a Project in main, shows the Dock with its name in the header, and puts it first in recent.toml and editor.state", async () => {
  const { run, state, find, calls, preferences, main, tree } = await projectsEditor();
  await run("project.open", { path: "/work/other" });
  await run("project.open", { path: "/work/my-game" });
  expect(calls).toEqual(["/work/other", "/work/my-game"]);
  expect(await main()?.call("world.hierarchy")).toBeDefined();
  expect(tree.findKey("dock")).toBeDefined();
  expect((await find("button", "my-game")).rect).toMatchObject({ x: size.header + 4, y: 10 });
  const s = await state();
  expect(s.project).toEqual({ path: "/work/my-game", name: "my-game" });
  expect(s.scene).toEqual({ path: "assets/scenes/main.scene", dirty: false });
  expect(s.recentProjects.map((p) => [p.path, p.name, p.exists])).toEqual([
    ["/work/my-game", "my-game", true],
    ["/work/other", "other", true],
  ]);
  expect(storedPaths(preferences.held)).toEqual(["/work/my-game", "/work/other"]);
  const [first] = (preferences.held.get("recent")?.projects ?? []) as { opened: string }[];
  const opened = first?.opened;
  expect(Date.now() - Date.parse(opened as string)).toBeLessThan(60_000);
});

test("Recent Projects lists each with its path and when it was opened, newest first; one whose folder is gone shows Not found and Remove, which drops it from recent.toml", async () => {
  const recent = {
    projects: [
      { path: "/work/my-game", opened: hoursAgo(2) },
      { path: "/work/gone", opened: hoursAgo(30) },
      { path: "/work/other", opened: "2026-11-12T12:00:00.000Z" },
    ],
  };
  const { nodes, find, click, hover, state, preferences } = await projectsEditor(
    {},
    {},
    { recent },
  );
  expect(rows(await nodes())).toEqual(["my-game", "gone", "other"]);
  const all = await nodes();
  for (const text of ["/work/my-game", "2h ago", "Nov 12, 2026", "Not found", "/work/gone"]) {
    expect(
      all.filter((n) => n.name === text),
      text,
    ).toHaveLength(1);
  }
  expect((await state()).recentProjects.map((p) => p.exists)).toEqual([true, false, true]);

  // A row under the pointer shows Remove in place of when it was opened.
  const removes = async (name: string) =>
    (await find("button", name)).children?.filter((n) => n.name === "Remove").length;
  expect(await removes("other")).toBe(0);
  await hover(await find("button", "other"));
  expect(await removes("other")).toBe(1);

  const remove = (await find("button", "gone")).children?.find((n) => n.name === "Remove");
  await click(remove as EditorUiNode);
  expect((await state()).recentProjects.map((p) => p.path)).toEqual([
    "/work/my-game",
    "/work/other",
  ]);
  expect(storedPaths(preferences.held)).toEqual(["/work/my-game", "/work/other"]);
});

test("a path in the home folder shows from ~, and one too long for its row is cut in its middle", async () => {
  const deep = `/home/me/${"nested/".repeat(12)}game`;
  const recent = { projects: [{ path: deep, opened: hoursAgo(1) }] };
  const { nodes } = await projectsEditor({}, {}, { recent });
  const shown = (await nodes()).find((n) => n.id.endsWith("row-0/path"))?.name ?? "";
  expect(shown).toMatch(/^~\/nested\/.*….*nested\/game$/);
  expect(shown.length).toBeLessThan(deep.length);
  expect(middleEllipsis("abcdefghij", 6, (s) => s.length)).toBe("ab…hij");
  expect(middleEllipsis("abc", 6, (s) => s.length)).toBe("abc");
});

test("a click on a recent Project's row opens it", async () => {
  const recent = { projects: [{ path: "/work/other", opened: hoursAgo(1) }] };
  const { find, click, state } = await projectsEditor({}, {}, { recent });
  await click(await find("button", "other"));
  expect((await state()).project).toEqual({ path: "/work/other", name: "other" });
});

test("Create copies the picked template into Location / Name and opens it; a folder already there shows its error under the form", async () => {
  const { find, click, type, state, disk, nodes } = await projectsEditor();
  await click(await find("button", "2D"));
  expect((await find("button", "2D")).states).toContain("selected");
  // Location starts at home, as no Project was opened yet.
  expect(disk.has("/home/me/my-game")).toBe(false);
  await click(await find("textbox", "Name"));
  await type("-2");
  await click(await find("button", "Create"));
  expect(disk.get("/home/me/my-game-2")?.template).toBe("2d");
  expect((await state()).project).toEqual({ path: "/home/me/my-game-2", name: "my-game-2" });

  const second = await projectsEditor();
  await second
    .run("project.new", { template: "3d", name: "notes", location: "/work" })
    .catch(() => {});
  expect((await second.state()).project).toBe(null);
  expect(
    (await second.nodes()).some((n) => n.name === "“notes” already exists in this folder."),
  ).toBe(true);
  expect(nodes).toBeDefined();
});

test("project.new from the Palette asks for the template, the name and the folder, and puts the new Project beside the last one opened", async () => {
  const recent = { projects: [{ path: "/work/other", opened: hoursAgo(1) }] };
  const { agent, state, frames, key, type, disk } = await projectsEditor({}, {}, { recent });
  await agent.call("editor.run_command", { id: "project.new", interactive: true });
  await frames();
  expect((await state()).focus.popup).toBe("quick-pick");
  await key("Enter");
  await key("End");
  await type("-3");
  await key("Enter");
  // The folder Quick Pick starts beside the last Project, its first item using that folder.
  await key("Enter");
  expect(disk.get("/work/my-game-3")?.template).toBe("3d");
  expect((await state()).project?.path).toBe("/work/my-game-3");
});

test("project.open without args walks folders in a Quick Pick: a folder goes into it, Up One Folder back out, and the first item opens the folder shown", async () => {
  const recent = { projects: [{ path: "/work/other", opened: hoursAgo(1) }] };
  const { agent, frames, key, type, state, nodes } = await projectsEditor({}, {}, { recent });
  await agent.call("editor.run_command", { id: "project.open", interactive: true });
  await frames();
  // Beside the last Project: Open “/work”, Up One Folder, then its folders.
  const listed = (await nodes()).filter((n) => n.role === "listitem").map((n) => n.name);
  expect(listed).toEqual(["Open “/work”", "Up One Folder", "my-game", "notes", "other"]);
  await type("notes");
  await key("Enter");
  await key("ArrowDown");
  await key("Enter");
  await type("my-game");
  await key("Enter");
  await key("Enter");
  expect((await state()).project?.path).toBe("/work/my-game");
});

test("on a Host with a file dialog, project.open without args asks for the folder in it instead", async () => {
  const asked: unknown[] = [];
  const { agent, frames, state } = await projectsEditor(
    {},
    {
      "rpc.discover": () => ({
        openrpc: "1.3.2",
        info: { title: "icicle", version: "0.0.0" },
        methods: [{ name: "host.pick_files", params: [], result: { name: "r", schema: {} } }],
      }),
      "host.pick_files": (params) => {
        asked.push(params);
        return { paths: ["/work/other"] };
      },
    },
  );
  await frames();
  await agent.call("editor.run_command", { id: "project.open", interactive: true });
  await frames();
  expect(asked).toEqual([{ folder: true }]);
  await expect.poll(async () => (await state()).project?.path).toBe("/work/other");
});

test("a folder that is no Project stays on the Start Screen and says so, as does one the Editor was started with", async () => {
  const { run, state, nodes } = await projectsEditor();
  await expect(run("project.open", { path: "/work/notes" })).rejects.toMatchObject({
    kind: "editor.command_failed",
  });
  expect((await state()).project).toBe(null);
  expect((await nodes()).some((n) => n.name === "“/work/notes” isn't a project.")).toBe(true);

  const given = await projectsEditor({ notAProject: "/work/notes" });
  expect((await given.nodes()).some((n) => n.name === "“/work/notes” isn't a project.")).toBe(true);
});

test("project.close drops main and goes back to the Start Screen; with unsaved changes it first asks Save, Don't Save or Cancel", async () => {
  const { run, agent, state, frames, key, calls, main, nodes } = await projectsEditor({
    open: "/work/my-game",
  });
  await run("entity.create-empty");
  expect(
    await agent.call("editor.run_command", { id: "project.close", interactive: true }),
  ).toEqual({ result: { prompted: "quick-pick" } });
  await frames();
  expect(
    (await nodes())
      .filter((n) => n.role === "option" || n.id.includes("palette"))
      .map((n) => n.name),
  ).toEqual(expect.arrayContaining(["Save", "Don't Save", "Cancel"]));
  await key("End");
  await key("Enter");
  expect((await state()).project).toEqual({ path: "/work/my-game", name: "my-game" });

  await agent.call("editor.run_command", { id: "project.close", interactive: true });
  await frames();
  await key("ArrowDown");
  await key("Enter");
  expect(calls).toEqual(["close"]);
  expect(main()).toBeUndefined();
  expect(await state()).toMatchObject({ project: null, scene: null });
  expect((await state()).recentProjects.map((p) => p.path)).toEqual(["/work/my-game"]);
});

test("a closed Project's files are gone from the Palette", async () => {
  const { run, nodes } = await projectsEditor(
    { open: "/work/my-game" },
    { "asset.list": () => ({ files: [{ path: "notes.txt" }] }) },
  );
  const listed = async () => {
    await run("palette.open", { query: "#" });
    return (await nodes()).some((n) => n.role === "listitem" && n.name === "notes, File");
  };
  await expect.poll(listed).toBe(true);
  await run("project.close");
  expect(await listed()).toBe(false);
});

test("closing the Project while playing stops Play, its Play App gone with the Project", async () => {
  let playing = false;
  const { run, state, frames } = await projectsEditor(
    { open: "/work/my-game" },
    {
      "host.create_app": () => {
        playing = true;
        return {};
      },
      "app.info": () => {
        if (!playing) throw new Error(`No App "play".`);
        return { time: 0, frame: 0 };
      },
    },
  );
  await run("play.toggle");
  expect((await state()).play).toBe("running");
  playing = false;
  await run("project.close");
  await frames(12);
  expect((await state()).play).toBe("stopped");
});

test("opening another Project brings its own Layout, open Hierarchy rows and recovery offer, and clears the Selection and Undo", async () => {
  const { run, state, disk } = await projectsEditor({ open: "/work/my-game" });
  const other = disk.get("/work/other");
  if (!other) throw new Error("No /work/other on the fake disk.");
  other.hierarchy.text = 'expanded = ["cube"]\n';
  other.recovery.text = JSON.stringify({ format: "icicle.scene@1", components: {}, entities: [] });
  await run("entity.create-empty");
  await run("assets.select", { paths: ["assets/scenes/main.scene"] });
  expect((await state()).undo.canUndo).toBe(true);
  await run("project.open", { path: "/work/other" });
  const s = await state();
  expect(s.undo.canUndo).toBe(false);
  expect(s.selection.entities).toEqual([]);
  expect(s.assetSelection).toEqual([]);
  expect(s.toasts.map((t) => t.actions)).toContainEqual([
    "scene.restore-recovery",
    "scene.discard-recovery",
  ]);
});

test("the header's Project button lists Recent Projects, Open Project…, New Project…, Reveal in File Manager and Close Project; File › Recent Projects lists the others there too", async () => {
  const recent = {
    projects: [
      { path: "/work/other", opened: hoursAgo(1) },
      { path: "/work/gone", opened: hoursAgo(2) },
    ],
  };
  const { find, click, nodes, run, frames } = await projectsEditor(
    { open: "/work/my-game" },
    {},
    { recent },
  );
  const project = await find("button", "my-game");
  expect(project.tooltip?.reason).toBeUndefined();
  await click(project);
  expect(names(await nodes(), "menuitem")).toEqual([
    "Recent Projects",
    "Open Project…",
    "New Project…",
    "Publish Project…",
    "Reveal in File Manager",
    "Close Project",
  ]);
  await run("menu.open", { path: ["file", "recent-projects"] });
  await frames(8);
  expect(names(await nodes(), "menuitem")).toContain("other");
  expect(names(await nodes(), "menuitem")).not.toContain("gone");
});

test("the window's Close button quits at once without changes; with them it asks first, and Cancel keeps the window", async () => {
  const sent: JsonObject[] = [];
  const host = {
    "host.window": () => ({
      width: 1600,
      height: 900,
      scaleFactor: 1,
      maximized: false,
      minimized: false,
      fullscreen: false,
      focused: true,
    }),
    "host.window_control": (params: JsonObject) => {
      sent.push(params);
      return { done: true };
    },
  };
  const { find, click, run, key, frames, state } = await projectsEditor(
    { open: "/work/my-game" },
    host,
  );
  await frames();
  await run("entity.create-empty");
  await click(await find("button", "Close"));
  expect((await state()).focus.popup).toBe("quick-pick");
  await key("Escape");
  expect(sent).toEqual([]);
  await click(await find("button", "Close"));
  await key("ArrowDown");
  await key("Enter");
  expect(sent).toEqual([{ action: "close" }]);

  sent.length = 0;
  const clean = await projectsEditor({}, host);
  await clean.frames();
  await clean.click(await clean.find("button", "Close"));
  expect(sent).toEqual([{ action: "close" }]);
});

test("another Project opened during a drag cancels it, and the pointer still held drags nothing in that one", async () => {
  const h = await projectsEditor({ open: "/work/my-game" });
  await h.run("selection.set", { entities: ["cube"] });
  await h.frames(4);
  const { rect } = await h.find("slider", "Position X");
  const [x, y] = [rect.x + rect.width / 2, rect.y + rect.height / 2];
  const input = async (...events: object[]) => {
    await h.agent.call("editor.input", { events: events as never });
    await h.frames(4);
  };
  const cube = async () => {
    const read = await h.main()?.call("world.get_components", { entity: "cube" });
    const transform = read?.components["icicle.Transform"] as Optional<{ translation: number[] }>;
    return transform?.translation[0];
  };
  await input({ kind: "pointer", phase: "down", x, y });
  await input({ kind: "pointer", phase: "move", x: x + 10, y, buttons: 1 });
  await input({ kind: "pointer", phase: "move", x: x + 60, y, dx: 50, dy: 0, buttons: 1 });
  expect(await cube()).not.toBe(0);
  await h.run("project.open", { path: "/work/other" });
  await h.run("selection.set", { entities: ["cube"] });
  await h.frames(4);
  await input(
    { kind: "pointer", phase: "move", x: x + 90, y, dx: 30, dy: 0, buttons: 1 },
    { kind: "pointer", phase: "up", x: x + 90, y },
  );
  expect([await cube(), (await h.state()).undo.depth]).toEqual([0, 0]);
  await h.run("entity.create-empty");
  expect((await h.state()).undo.depth).toBe(1);
});

test("another Project's main is met once the Editor is there: the last one's cameras never reach it, and its own are read", async () => {
  const projection = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, -1, 0, 0, 0.1, 0];
  const overrides: JsonObject[] = [];
  const going = Promise.withResolvers<void>();
  let z = -5;
  const h = await projectsEditor(
    { open: "/work/my-game", started: () => going.promise },
    {
      "render.view_info": () => ({
        views: [
          {
            id: "camera-1",
            window: "main",
            view: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, z, 1],
            projection,
          },
        ],
        windows: [],
      }),
      "render.set_view_override": (params) => {
        overrides.push(params);
        return {};
      },
    },
  );
  await h.run("viewport.set-camera", { translation: [1, 2, 3], rotation: [0, 0, 0, 1] });
  await h.frames(2);
  expect(overrides).toHaveLength(1);
  z = -8;
  const opening = h.run("project.open", { path: "/work/other" });
  await h.frames(6);
  going.resolve();
  await opening;
  await h.frames(6, 0.1);
  expect(overrides).toHaveLength(1);
  const camera = (await h.state()).viewports[0]?.camera;
  expect(camera?.transform.translation.map(Math.round)).toEqual([0, 0, 8]);
});

test("another Project starts with no row hidden, no Hierarchy filter and an unlocked Inspector, though it has an Entity of the same Scene Id", async () => {
  const hidden: number[] = [];
  const h = await projectsEditor(
    { open: "/work/my-game" },
    {
      "render.set_hidden": ({ entities }) => {
        hidden.push((entities as number[]).length);
        return null;
      },
    },
  );
  const rows = async () => names(await h.nodes(), "treeitem");
  const lock = async () => (await h.find("button", "Lock Inspector")).states;
  await h.run("selection.set", { entities: ["cube"] });
  await h.run("inspector.toggle-lock");
  await h.run("hierarchy.toggle-hidden", { entities: ["cube"] });
  await h.run("hierarchy.filter", { text: "nothing" });
  await h.frames(4);
  expect(hidden.at(-1)).toBe(1);
  expect(await rows()).toEqual([]);
  expect(await lock()).toContain("checked");

  await h.run("project.open", { path: "/work/other" });
  await h.frames(6);
  expect(hidden.at(-1)).toBe(0);
  expect(await rows()).toEqual(["cube"]);
  expect(await lock()).not.toContain("checked");
});

test("another Project's Timeline plays nothing, though its Entity of the same Scene Id has a clip of the same name", async () => {
  const previews: JsonObject[] = [];
  const h = await projectsEditor(
    { open: "/work/my-game" },
    {
      "world.get_components": () => ({
        entity: 0,
        sceneId: "cube",
        components: {
          "icicle.AnimationPlayer": {
            clip: ["icicle.animationClip:moves.anim", null, null, null],
            weight: [1, 0, 0, 0],
            time: [0, 0, 0, 0],
          },
          "icicle.SceneInstance": { scene: "icicle.scene:puppet.scene" },
        },
      }),
      "asset.load": () => ({}),
      "asset.info": () => ({ state: "ready", generation: 1, pending: false }),
      "asset.read": () => ({ json: { duration: 2, channels: [] } }),
      "animation.clip_channels": () => ({ duration: 2, channels: [] }),
      "animation.preview": (params) => {
        previews.push(params);
        return null;
      },
      "animation.clear_preview": () => null,
    },
  );
  await h.run("panel.focus.timeline");
  await h.run("selection.set", { entities: ["cube"] });
  await h.frames(8);
  await h.run("timeline.toggle-playback");
  await h.frames(8);
  expect(previews.length).toBeGreaterThan(0);
  // Before a frame shows the new main, an agent selects there as it opens it.
  await h.agent.call("editor.run_command", {
    id: "project.open",
    args: { path: "/work/other" },
  });
  previews.length = 0;
  await h.agent.call("editor.run_command", {
    id: "selection.set",
    args: { entities: ["cube"] },
  });
  await h.frames(8);
  expect((await h.state()).project?.name).toBe("other");
  expect(previews).toEqual([]);
});

test("a Project closed while its game has the input leaves the Shortcuts to the Editor", async () => {
  const h = await projectsEditor(
    { open: "/work/my-game" },
    {
      "host.create_app": () => ({}),
      "host.set_input_focus": () => null,
      "host.window": () => ({ maximized: false, inputFocus: { appId: "play", window: "main" } }),
    },
  );
  const inputToGame = async () => (await h.state()).context.inputToGame;
  await h.run("play.toggle");
  await h.frames(4);
  const { x, y, width, height } = h.tree.findKey("game-picture") as LaidOutUiNode;
  await h.click({ rect: { x, y, width, height } });
  expect(await inputToGame()).toBe(true);
  await h.run("project.close");
  await h.frames(4);
  expect(await inputToGame()).toBe(false);
});

test("project.publish asks for unsaved changes, target, name and folder, publishes and offers Reveal Output in its Toast", async () => {
  const { run, agent, state, frames, key, type, find, click, published, revealed } =
    await projectsEditor({ open: "/work/my-game" });
  await run("entity.create-empty");
  await agent.call("editor.run_command", { id: "project.publish", interactive: true });
  await frames();
  // Unsaved changes prompt: pick Don't Save (second option).
  await key("ArrowDown");
  await key("Enter");
  await frames();
  // Target Quick Pick: pick Web (second option).
  await key("ArrowDown");
  await key("Enter");
  await frames();
  // Name InputBox: append -release to default name my-game.
  await key("End");
  await type("-release");
  await key("Enter");
  await frames();
  // Folder Quick Pick: accept default parent folder (/work).
  await key("Enter");
  await frames(4);

  expect(published).toEqual([
    { target: "web", outDir: "/work", name: "my-game-release", bake: undefined },
  ]);
  const s = await state();
  expect(s.toasts).toContainEqual(
    expect.objectContaining({
      kind: "info",
      text: "Published “my-game-release”.",
      detail: "/work/my-game-release-web",
      actions: ["project.reveal-published"],
    }),
  );
  await click(await find("button", "Reveal Output"));
  expect(revealed).toEqual(["/work/my-game-release-web"]);
});

test("project.publish accepts direct protocol args, blocks concurrent runs, and reports errors in a Toast", async () => {
  const gate = Promise.withResolvers<void>();
  let failNext = false;
  const h = await projectsEditor({
    open: "/work/my-game",
    async publish(request) {
      await gate.promise;
      if (failNext) throw new Error("Missing mesh asset");
      return {
        target: request.target,
        outputDir: `${request.outDir}/${request.name}-web`,
        entry: `${request.outDir}/${request.name}-web/index.html`,
        bakedAssets: 3,
      };
    },
  });

  const pending = h.agent.call("editor.run_command", {
    id: "project.publish",
    args: { target: "web", outDir: "/work/out", name: "demo" },
  });
  await h.frames();
  await expect(
    h.agent.call("editor.run_command", {
      id: "project.publish",
      args: { target: "desktop", outDir: "/work/out" },
    }),
  ).rejects.toMatchObject({ kind: "editor.command_disabled" });

  gate.resolve();
  expect(await pending).toEqual({
    result: {
      target: "web",
      outputDir: "/work/out/demo-web",
      entry: "/work/out/demo-web/index.html",
      bakedAssets: 3,
    },
  });

  failNext = true;
  await expect(
    h.run("project.publish", { target: "desktop", outDir: "/work/out", name: "broken" }),
  ).rejects.toMatchObject({ kind: "editor.command_failed" });
  expect((await h.state()).toasts).toContainEqual(
    expect.objectContaining({
      kind: "error",
      text: "Couldn't publish “broken”.",
      detail: "Missing mesh asset",
    }),
  );
});

test("project.publish is disabled when no Project is open or the host cannot publish", async () => {
  const closed = await projectsEditor();
  await expect(closed.run("project.publish")).rejects.toMatchObject({
    kind: "editor.command_disabled",
  });

  const noPublish = await projectsEditor({ open: "/work/my-game", publish: null });
  await expect(noPublish.run("project.publish")).rejects.toMatchObject({
    kind: "editor.command_disabled",
  });
});
