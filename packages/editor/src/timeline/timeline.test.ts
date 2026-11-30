import {
  AnimationPlugin,
  encodeAnimationClip,
  IcicleError,
  InputModifier,
  type JsonObject,
  targetId,
  tomlText,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { type ProjectEditor, projectEditor } from "../project-editor.fixture.ts";
import type { EditorUiNode } from "../protocol.ts";
import { frameAll, timeToX } from "./time.ts";

const HIPS = targetId("Hips");
const AUTHORED = "icicle.animationClip:moves.anim.toml";
const IMPORTED = "icicle.animationClip:walk.clip";

/** A puppet with an animated Hips. */
const puppet = tomlText({
  format: "icicle.scene@1",
  components: { "icicle.Transform": 1, "icicle.AnimationTarget": 1 },
  entities: [
    {
      id: "Hips",
      components: {
        "icicle.Transform": { translation: [0, 0, 0], rotation: [0, 0, 0, 1], scale: [1, 1, 1] },
        "icicle.AnimationTarget": { player: null, id: HIPS },
      },
    },
  ],
});

/** Moves the Hips 4 m along +X over 2 s, with a key a second. */
const moves = {
  duration: 2,
  targetPaths: { [HIPS]: "Hips" },
  channels: [
    {
      target: HIPS,
      path: "translation",
      interpolation: "linear",
      times: [0, 1, 2],
      values: [0, 0, 0, 2, 0, 0, 4, 0, 0],
    },
  ],
};

/**
 * A Project whose `dancer` is a puppet instance with an Animation Player on `player`'s clip, and
 * whose `cube` has none; the Timeline is open and `dancer` selected.
 */
async function timeline(
  player = AUTHORED,
  ready = true,
  host: Parameters<typeof projectEditor>[1] = {},
): Promise<ProjectEditor> {
  const editor = await projectEditor({}, host, 1600, {
    plugins: [AnimationPlugin],
    assets: {
      "puppet.scene.toml": puppet,
      "walk.clip": encodeAnimationClip({ channels: moves.channels as never }),
      "moves.anim.toml": tomlText(moves),
    },
  });
  await editor.main.call("world.apply", {
    ops: [
      {
        op: "spawn",
        sceneId: "dancer",
        components: {
          "icicle.SceneInstance": { scene: "icicle.scene:puppet.scene.toml" },
          "icicle.AnimationPlayer": { clip: [player, null, null, null], weight: [1, 0, 0, 0] },
        },
      },
    ],
  });
  if (!ready) {
    await editor.run("panel.focus.timeline");
    await editor.run("selection.set", { entities: ["dancer"] });
    return editor;
  }
  await settle(editor);
  await editor.run("panel.focus.timeline");
  await editor.run("selection.set", { entities: ["dancer"] });
  await settle(editor);
  return editor;
}

/** Lets `main` load what it was asked for and the Editor read it. */
async function settle({ app, frames }: ProjectEditor, n = 8): Promise<void> {
  for (let i = 0; i < n; i++) {
    await app.assets.settled();
    app.step(0);
    await frames(1);
  }
}

const RULER = "Timeline ruler";

/** Where time `t` is, in window pixels, on the track row `row` or on the ruler. */
async function at(
  editor: ProjectEditor,
  t: number,
  row: number | "ruler" = 0,
): Promise<[number, number]> {
  const ruler = await editor.find("slider", RULER);
  const view = frameAll(moves.duration, ruler.rect.width);
  const track =
    row === "ruler"
      ? ruler
      : ((await editor.nodes()).filter((n) => n.role === "listitem")[row] as EditorUiNode);
  return [ruler.rect.x + timeToX(view, t), track.rect.y + track.rect.height / 2];
}

const pointer = (phase: "down" | "move" | "up", [x, y]: readonly number[], modifiers = 0) => ({
  kind: "pointer" as const,
  phase,
  x: x as number,
  y: y as number,
  modifiers,
  ...(phase === "move" && { buttons: 1 }),
});

async function input(editor: ProjectEditor, ...events: JsonObject[]): Promise<void> {
  await editor.agent.call("editor.input", { events: events as never });
  await settle(editor, 4);
}

const fileTimes = async (editor: ProjectEditor) => {
  const { json } = await editor.main.call("asset.read", { path: "moves.anim.toml" });
  return (json as typeof moves).channels[0]?.times;
};

const hips = async (editor: ProjectEditor) => {
  const { components } = await editor.main.call("world.get_components", {
    entity: "dancer/Hips",
    components: ["icicle.Transform"],
  });
  return (components["icicle.Transform"] as { translation: number[] }).translation;
};

const names = async (editor: ProjectEditor) => (await editor.nodes()).map((n) => n.name);

test("the Timeline shows each channel of the selected entity's clip as a track named by its target and property", async () => {
  const editor = await timeline();
  const tracks = (await editor.nodes()).filter((n) => n.role === "listitem");
  expect(tracks.map((n) => n.name)).toEqual(["Hips · translation"]);
  expect(await names(editor)).toContain("moves, Animation Clip");
});

test("pressing and dragging on the ruler previews the pose at the frame under the pointer, and never writes the World's Scene", async () => {
  const editor = await timeline();
  const before = (await editor.main.call("scene.save", {})).scene;
  await input(editor, pointer("down", await at(editor, 0.5, "ruler")));
  const previews = () =>
    editor.sent.filter((m) => m.method === "animation.preview").map((m) => m.params);
  expect(previews().at(-1)).toEqual({ entity: "dancer", clip: AUTHORED, time: 0.5 });
  expect(await hips(editor)).toEqual([1, 0, 0]);
  const later = await at(editor, 1.51, "ruler");
  await input(editor, pointer("move", later), pointer("up", later));
  // 1.51 s is nearest the frame 45, at 1.5 s.
  expect(previews().at(-1)?.time).toBe(1.5);
  expect((await editor.main.call("scene.save", {})).scene).toEqual(before);
});

test("dragging a key moves it by whole frames, previews the clip while it moves and writes it once on release, as one Undo Group", async () => {
  const editor = await timeline();
  const start = await at(editor, 1);
  const end = await at(editor, 1.5);
  await input(editor, pointer("down", start));
  await input(editor, pointer("move", [start[0] + 10, start[1]]));
  await input(editor, pointer("move", end));
  expect(editor.sent.some((m) => m.method === "asset.preview")).toBe(true);
  expect(editor.sent.some((m) => m.method === "asset.write")).toBe(false);
  await input(editor, pointer("up", end));
  expect(editor.sent.filter((m) => m.method === "asset.write")).toHaveLength(1);
  expect(await fileTimes(editor)).toEqual([0, 1.5, 2]);
  const { undo } = await editor.state();
  expect([undo.undoLabel, undo.depth]).toEqual(["Move Keys", 1]);

  await editor.run("edit.undo");
  await settle(editor);
  expect(await fileTimes(editor)).toEqual([0, 1, 2]);
  await editor.run("edit.redo");
  await settle(editor);
  expect(await fileTimes(editor)).toEqual([0, 1.5, 2]);
});

test("a key selected with a click goes with Delete, which undo brings back; a box drag selects the keys inside it", async () => {
  const editor = await timeline();
  await input(editor, pointer("down", await at(editor, 1)), pointer("up", await at(editor, 1)));
  await input(editor, { kind: "key", key: "Delete" });
  expect(await fileTimes(editor)).toEqual([0, 2]);
  expect((await editor.state()).undo.undoLabel).toBe("Delete Keys");
  await editor.run("edit.undo");
  await settle(editor);
  expect(await fileTimes(editor)).toEqual([0, 1, 2]);

  const [x0, y] = await at(editor, 0.75);
  const [x1] = await at(editor, 2.2);
  await input(editor, pointer("down", [x0, y - 6]));
  await input(editor, pointer("move", [x1, y + 6]), pointer("up", [x1, y + 6]));
  await input(editor, { kind: "key", key: "Delete" });
  expect(await fileTimes(editor)).toEqual([0]);
});

test("Add Key keys the selected track at the playhead with the clip's value there", async () => {
  const editor = await timeline();
  const half = await at(editor, 0.5, "ruler");
  await input(editor, pointer("down", half), pointer("up", half));
  const track = (await editor.nodes()).find((n) => n.role === "listitem") as EditorUiNode;
  await editor.click({ rect: { ...track.rect, width: 40 } });
  await editor.run("timeline.add-key");
  await settle(editor);
  const { json } = await editor.main.call("asset.read", { path: "moves.anim.toml" });
  expect((json as typeof moves).channels[0]).toMatchObject({
    times: [0, 0.5, 1, 2],
    values: [0, 0, 0, 1, 0, 0, 2, 0, 0, 4, 0, 0],
  });
  expect((await editor.state()).undo.undoLabel).toBe("Add Key");
});

test("while playing a key deleted goes from main's clip file onto main's Undo, which undo brings back after Stop", async () => {
  const editor = await timeline();
  await editor.run("play.toggle");
  await settle(editor);
  await input(editor, pointer("down", await at(editor, 1)), pointer("up", await at(editor, 1)));
  await editor.run("timeline.delete-keys");
  expect(await fileTimes(editor)).toEqual([0, 2]);
  expect(editor.sent.filter((m) => m.method === "asset.write").map((m) => m.appId)).toEqual([
    "main",
  ]);
  await editor.run("play.toggle");
  expect((await editor.state()).undo.undoLabel).toBe("Delete Keys");
  await editor.run("edit.undo");
  await settle(editor);
  expect(await fileTimes(editor)).toEqual([0, 1, 2]);
});

test("while playing the commands that write main's World wait for Stop, with the reason; a key edit of its clip file does not", async () => {
  const editor = await timeline();
  const reasons = async () => {
    const commands = await editor.agent.call("editor.commands", {});
    return ["add-player", "assign-clip", "make-editable", "add-key"].map(
      (id) => commands.find((c) => c.id === `timeline.${id}`)?.disabledReason,
    );
  };
  expect((await reasons())[1]).toBeUndefined();
  await editor.run("play.toggle");
  await settle(editor);
  const wait = "Available while not playing";
  expect(await reasons()).toEqual([wait, wait, wait, undefined]);
  await expect(editor.run("timeline.assign-clip", { clip: IMPORTED })).rejects.toMatchObject({
    kind: "editor.command_disabled",
  });
  await editor.run("play.toggle");
  expect((await reasons())[1]).toBeUndefined();
});

test("a pose preview shows again on an App that takes main's place", async () => {
  const editor = await timeline();
  const half = await at(editor, 0.5, "ruler");
  await input(editor, pointer("down", half), pointer("up", half));
  await settle(editor);
  const poses = () => editor.sent.filter((m) => m.method === "animation.preview").length;
  const before = poses();
  expect(before).toBeGreaterThan(0);
  await editor.rebuildMain();
  await settle(editor);
  expect(poses()).toBeGreaterThan(before);
});

test("while playing the playhead follows the Play App's Animation Player and a press on the ruler leaves it there", async () => {
  const editor = await timeline();
  await editor.run("play.toggle");
  const game = editor.play();
  if (!game) throw new Error("No Play App.");
  for (let i = 0; i < 8; i++) {
    await game.assets.settled();
    await editor.playFrames(1, 0);
  }
  await editor.playFrames(30, 1 / 60);
  await settle(editor, 4);
  const playhead = async () => {
    const { components } = await editor.endpoint("play").call("world.get_components", {
      entity: "dancer",
      components: ["icicle.AnimationPlayer"],
    });
    return (components["icicle.AnimationPlayer"] as { time: number[] }).time[0] as number;
  };
  const shown = await playhead();
  expect(shown).toBeGreaterThan(0.3);
  expect(await names(editor)).toContain(`${shown.toFixed(2)} s`);
  await input(
    editor,
    pointer("down", await at(editor, 1.5, "ruler")),
    pointer("up", await at(editor, 1.5, "ruler")),
  );
  expect(await names(editor)).toContain(`${shown.toFixed(2)} s`);
  expect(editor.sent.filter((m) => m.method === "animation.preview")).toEqual([]);
});

test("while playing a runtime Entity selected by its Entity Id shows its own clip, never that of main's Entity with that number", async () => {
  const editor = await timeline();
  await editor.run("play.toggle");
  const game = editor.endpoint("play");
  await settle(editor, 4);
  const player = { "icicle.AnimationPlayer": { clip: [IMPORTED, null, null, null] } };
  const { entity } = await game.call("world.spawn_entity", { components: player });
  await editor.run("selection.set", { entities: [`#${entity}`] });
  await settle(editor, 4);
  expect(await names(editor)).toContain("walk, Animation Clip");

  // main's, which the Editor does not show.
  let bare = 0;
  while (bare <= entity)
    bare = (await editor.main.call("world.spawn_entity", { components: player })).entity;
  await editor.run("selection.set", { entities: [`#${bare}`] });
  await settle(editor, 4);
  expect(await names(editor)).toContain("No Animation Player on this entity.");
});

test("a key deleted leaves the numbers of the others in the file as they were", async () => {
  const editor = await timeline();
  const values = [0.1, 0.2, 0.3, 1.1, 0.7, 0.9, 4.3, -0.6, 1e-3];
  const times = [0, 1.1, 2];
  const channels = [{ ...moves.channels[0], times, values }];
  await editor.main.call("asset.write", {
    path: "moves.anim.toml",
    json: { ...moves, duration: 2, channels } as JsonObject,
  });
  await editor.frames(2, 0.3);
  await settle(editor);
  await input(editor, pointer("down", await at(editor, 1.1)), pointer("up", await at(editor, 1.1)));
  await editor.run("timeline.delete-keys");
  await settle(editor);
  const { json } = await editor.main.call("asset.read", { path: "moves.anim.toml" });
  expect((json as typeof moves).channels[0]).toMatchObject({
    times: [0, 2],
    values: [0.1, 0.2, 0.3, 4.3, -0.6, 1e-3],
  });
});

test("Space plays the preview from the playhead and pauses it again; playback loops at the clip's end", async () => {
  const editor = await timeline();
  const near = await at(editor, 1.9, "ruler");
  await input(editor, pointer("down", near), pointer("up", near));
  await input(editor, { kind: "key", key: " ", code: "Space" });
  await editor.frames(12, 1 / 60);
  await settle(editor, 2);
  const times = editor.sent
    .filter((m) => m.method === "animation.preview")
    .map((m) => m.params.time);
  const last = times.at(-1) as number;
  // From 1.9 s, 0.2 s and more on wraps past 2 s to the start.
  expect(last).toBeGreaterThan(0);
  expect(last).toBeLessThan(1.9);
  await input(editor, { kind: "key", key: " ", code: "Space" });
  const count = editor.sent.filter((m) => m.method === "animation.preview").length;
  await editor.frames(6, 1 / 60);
  expect(editor.sent.filter((m) => m.method === "animation.preview").length).toBe(count);
});

test("an imported clip is read-only until Make Editable copies it to a .anim.toml file the Animation Player then plays, which undo puts back", async () => {
  const editor = await timeline(IMPORTED);
  const command = (await editor.agent.call("editor.commands", {})).find(
    (c) => c.id === "timeline.delete-keys",
  );
  expect(command?.disabledReason).toBe("Imported clips are read-only");
  await editor.run("timeline.make-editable");
  await settle(editor);
  const { json } = await editor.main.call("asset.read", { path: "walk.anim.toml" });
  expect((json as typeof moves).channels[0]?.times).toEqual([0, 1, 2]);
  const slots = async () => {
    const { components } = await editor.main.call("world.get_components", {
      entity: "dancer",
      components: ["icicle.AnimationPlayer"],
    });
    return (components["icicle.AnimationPlayer"] as { clip: string[] }).clip[0];
  };
  expect(await slots()).toBe(
    (await editor.main.call("asset.info", { ref: "icicle.animationClip:walk.anim.toml" })).ref,
  );
  expect(await names(editor)).toContain("walk, Animation Clip");
  await editor.run("edit.undo");
  expect(await slots()).toBe(IMPORTED);
});

test("Make Editable numbers a name that is taken, and tells at once why a file cannot be written", async () => {
  const editor = await timeline(IMPORTED);
  await editor.main.call("asset.write", { path: "walk.anim.toml", json: { channels: [] } });
  await editor.run("timeline.make-editable");
  await settle(editor);
  expect(await names(editor)).toContain("walk-2, Animation Clip");

  let writes = 0;
  const refused = await timeline(IMPORTED, true, {
    "asset.write": () => {
      writes++;
      throw new IcicleError("icicle.invalid_params", "Clips may not be empty.");
    },
  });
  await expect(refused.run("timeline.make-editable")).rejects.toThrow();
  expect((await refused.state()).toasts).toMatchObject([{ detail: "Clips may not be empty." }]);
  expect(writes).toBe(1);
});

test("the Timeline tells what is missing: a selection, then an Animation Player, which its button adds", async () => {
  const editor = await timeline();
  await editor.run("selection.none");
  await settle(editor);
  expect(await names(editor)).toContain("No Animation Clip selected.");
  await editor.run("selection.set", { entities: ["cube"] });
  await settle(editor);
  expect(await names(editor)).toContain("No Animation Player on this entity.");
  await editor.click(await editor.find("button", "Add Animation Player"));
  await settle(editor);
  const { components } = await editor.main.call("world.get_components", { entity: "cube" });
  expect(Object.keys(components)).toContain("icicle.AnimationPlayer");
  expect(await names(editor)).toContain("No clips on this Animation Player.");
  expect((await editor.find("button", "Assign Clip…")).states).not.toContain("disabled");
});

test("Ctrl+wheel over the tracks zooms the time axis about the pointer", async () => {
  const editor = await timeline();
  const [x, y] = await at(editor, 1);
  const before = (await editor.nodes()).filter((n) => n.name?.match(/^\d+$/)).map((n) => n.rect.x);
  await input(editor, {
    kind: "wheel",
    x,
    y,
    dy: -1,
    modifiers: InputModifier.Control,
  });
  const after = (await editor.nodes()).filter((n) => n.name?.match(/^\d+$/)).map((n) => n.rect.x);
  expect(after).not.toEqual(before);
});

test("a clip still loading when the entity is selected shows once it is ready", async () => {
  const editor = await timeline(AUTHORED, false);
  await editor.frames(3);
  expect(await names(editor)).toContain("Loading the clip…");
  await settle(editor, 12);
  expect((await editor.nodes()).filter((n) => n.role === "listitem")).toHaveLength(1);
});

test("Choose Animation Clip shows another clip, an imported one read-only with Make Clip Editable", async () => {
  const editor = await timeline();
  await editor.run("timeline.pick-clip", { clip: IMPORTED });
  await settle(editor);
  expect(await names(editor)).toEqual(
    expect.arrayContaining(["walk, Animation Clip", "Make Clip Editable"]),
  );
  const tracks = (await editor.nodes()).filter((n) => n.role === "listitem");
  expect(tracks.map((n) => n.name)).toEqual([`#${HIPS} · translation`]);
});

test("a Timeline focused while its clip loads has the keys once it shows", async () => {
  const editor = await timeline(AUTHORED, false);
  await editor.frames(3);
  await settle(editor, 12);
  expect((await editor.state()).focus.panel).toBe("timeline");
  await input(editor, { kind: "key", key: "ArrowRight", code: "ArrowRight" });
  expect(
    editor.sent.filter((m) => m.method === "animation.preview").at(-1)?.params.time,
  ).toBeCloseTo(1 / 30, 6);
});

test("Right and Left step the playhead a frame, and with Shift ten frames", async () => {
  const editor = await timeline();
  const last = () =>
    editor.sent.filter((m) => m.method === "animation.preview").at(-1)?.params.time;
  const key = (code: "ArrowRight" | "ArrowLeft", modifiers = 0) =>
    input(editor, { kind: "key", key: code, code, modifiers });
  await key("ArrowRight", InputModifier.Shift);
  expect(last()).toBeCloseTo(10 / 30, 6);
  await key("ArrowRight");
  expect(last()).toBeCloseTo(11 / 30, 6);
  await key("ArrowLeft", InputModifier.Shift);
  expect(last()).toBeCloseTo(1 / 30, 6);
});

test("a clip another client gives the Animation Player shows without the Selection changing", async () => {
  const editor = await timeline();
  await editor.main.call("world.apply", {
    ops: [
      {
        op: "mutate",
        entity: "dancer",
        components: { "icicle.AnimationPlayer": { clip: [IMPORTED, null, null, null] } },
      },
    ],
  });
  await settle(editor);
  expect(await names(editor)).toContain("walk, Animation Clip");
});

/** Another client's edit of the clip's file: its middle key `at`. */
const agentMoves = (editor: ProjectEditor, at: number) =>
  editor.main.call("asset.write", {
    path: "moves.anim.toml",
    json: { ...moves, channels: moves.channels.map((c) => ({ ...c, times: [0, at, 2] })) },
  });

test("a change another client writes to the clip's file shows in the tracks, which the next drag starts from", async () => {
  const editor = await timeline();
  await agentMoves(editor, 0.5);
  await editor.frames(2, 0.3);
  await settle(editor);
  const start = await at(editor, 0.5);
  const end = await at(editor, 1.5);
  await input(editor, pointer("down", start));
  await input(editor, pointer("move", end), pointer("up", end));
  expect(await fileTimes(editor)).toEqual([0, 1.5, 2]);
  await editor.run("edit.undo");
  expect(await fileTimes(editor)).toEqual([0, 0.5, 2]);
});

test("a key let go over what another client wrote meanwhile tells so, shows that and leaves no Undo Group", async () => {
  const editor = await timeline();
  const start = await at(editor, 1);
  const end = await at(editor, 1.5);
  await input(editor, pointer("down", start));
  await input(editor, pointer("move", end));
  await agentMoves(editor, 0.5);
  await editor.frames(2, 0.3);
  await input(editor, pointer("up", end));
  await settle(editor);
  expect(await fileTimes(editor)).toEqual([0, 0.5, 2]);
  expect((await editor.state()).toasts.map((t) => t.text)).toEqual(["Couldn't save “moves”."]);
  expect((await editor.state()).undo.depth).toBe(0);
  expect(await editor.main.call("asset.info", { ref: AUTHORED })).not.toHaveProperty("previewed");
  const key = await at(editor, 0.5);
  await input(editor, pointer("down", key), pointer("up", key));
  await editor.run("timeline.delete-keys");
  expect(await fileTimes(editor)).toEqual([0, 2]);
});

test("Play started during a drag of a key puts it back, and the file and main's Undo stay as they were", async () => {
  const editor = await timeline();
  const start = await at(editor, 1);
  const end = await at(editor, 1.5);
  await input(editor, pointer("down", start));
  await input(editor, pointer("move", end));
  await editor.run("play.toggle");
  await settle(editor);
  expect(editor.sent.filter((m) => m.method === "asset.reload")).toHaveLength(1);
  await input(editor, pointer("move", start), pointer("up", end));
  await editor.run("play.toggle");
  expect(editor.sent.some((m) => m.method === "asset.write")).toBe(false);
  expect(await fileTimes(editor)).toEqual([0, 1, 2]);
  await editor.run("entity.create-empty");
  expect((await editor.state()).undo.depth).toBe(1);
});

test("another clip shown during a drag of a key puts the key back and writes neither file", async () => {
  const editor = await timeline();
  await input(editor, pointer("down", await at(editor, 1)));
  await input(editor, pointer("move", await at(editor, 1.5)));
  await editor.run("timeline.pick-clip", { clip: IMPORTED });
  await settle(editor);
  await input(editor, pointer("up", await at(editor, 1.5)));
  expect(editor.sent.some((m) => m.method === "asset.write")).toBe(false);
  expect(editor.sent.filter((m) => m.method === "asset.reload").map((m) => m.params.ref)).toEqual([
    AUTHORED,
  ]);
  expect((await editor.state()).undo.depth).toBe(0);
});

test("a Play App gone during a drag of a key puts it back, as Stop does", async () => {
  const editor = await timeline();
  await editor.run("play.toggle");
  await editor.run("panel.focus.timeline");
  await settle(editor);
  const [start, end] = [await at(editor, 1), await at(editor, 1.5)];
  await input(editor, pointer("down", start));
  await input(editor, pointer("move", end));
  expect(editor.sent.some((m) => m.method === "asset.preview")).toBe(true);
  await editor.endpoint("main").call("host.dispose_app", { appId: "play" });
  await settle(editor, 12);
  expect((await editor.state()).play).toBe("stopped");
  expect(editor.sent.filter((m) => m.method === "asset.reload")).toHaveLength(1);
  await input(editor, pointer("move", start), pointer("up", end));
  expect(editor.sent.some((m) => m.method === "asset.write")).toBe(false);
  expect((await editor.state()).undo.depth).toBe(0);
});

test("Assign Clip lists every Animation Clip of the Project by its name", async () => {
  const editor = await timeline();
  await editor.agent.call("editor.run_command", { id: "timeline.assign-clip", interactive: true });
  await editor.frames();
  const listed = (await editor.nodes()).filter(
    (n) => n.role === "listitem" && n.id.startsWith("shell/palette/"),
  );
  expect(listed.map((n) => n.name)).toEqual(["moves, Animation Clip"]);
});
