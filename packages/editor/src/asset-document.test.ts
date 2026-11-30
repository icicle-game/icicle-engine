import {
  type App,
  AssetKindKind,
  createApp,
  createInspectionClient,
  definePlugin,
  InspectionPlugin,
  type JsonObject,
  type JsonValue,
  memoryAssetSource,
  type Optional,
  parseToml,
  serveInspection,
  tomlText,
} from "@icicle-engine/core";
import { expect, onTestFinished, test } from "vitest";
import { createAppSession } from "./app-session.ts";
import { createAssetDocuments } from "./asset-document.ts";
import type { Toast } from "./commands/registry.ts";
import { enUS } from "./i18n/en-US/index.ts";
import { NO_SELECTION } from "./selection/selection.ts";

const HERO = "hero.game.thing.toml";
const REF = "game.thing:hero.game.thing.toml";

/** An Asset Kind whose files hold `{n, note?}` with `n` not negative. */
const things = definePlugin({
  name: "game.things",
  build(app) {
    app.add(AssetKindKind, {
      id: "game.thing",
      extensions: [".game.thing.toml"],
      decode(bytes: Uint8Array) {
        const doc = parseToml(new TextDecoder().decode(bytes)) as JsonObject;
        if ((doc.n as number) < 0) throw new Error("n is negative.");
        return doc;
      },
      describe: (doc: unknown) => doc as JsonValue,
      author(json: JsonValue) {
        if (((json as JsonObject).n as number) < 0) throw new Error("n is negative.");
        return new TextEncoder().encode(tomlText(json as JsonObject));
      },
    });
  },
});

/**
 * The documents of an Edit App holding `hero.game.thing.toml` and `other.game.thing.toml`, of `n` 1, whose `hidden` the
 * Panel does not take.
 */
async function documents() {
  const appWith = async (n: number) => {
    const app: App = createApp({
      plugins: [
        InspectionPlugin,
        things,
        definePlugin({
          name: "game.assets",
          register: [
            memoryAssetSource("game.files", {
              [HERO]: `n = ${n}\n`,
              "other.game.thing.toml": "n = 1\n",
            }),
          ],
        }),
      ],
      mode: "edit",
    });
    onTestFinished(() => app.dispose());
    await app.start();
    return app;
  };
  let app = await appWith(1);
  const sent: string[] = [];
  /** Awaited before each call of this method reaches the App, as of a slow Host. */
  const slow = new Map<string, Promise<void>>();
  const toasts: Toast[] = [];
  const main = createAppSession({
    id: "main",
    connect: () => async (message, signal) => {
      const { method } = JSON.parse(message);
      sent.push(method);
      await slow.get(method);
      return serveInspection(app)(message, signal);
    },
    selection: { current: NO_SELECTION, set() {} },
    now: () => 0,
  });
  let cursor: Optional<number>;
  const all = createAssetDocuments<JsonObject>({
    main,
    kind: "game.thing",
    extension: ".game.thing.toml",
    decode(info, json) {
      if (info.state !== "ready") throw new Error(info.error);
      const { hidden: _, ...doc } = json as JsonObject;
      return doc;
    },
    nameOf: (path) => path.replace(/^.*\/|\..*$/g, ""),
    encode: (doc) => doc,
    toast: (t) => void toasts.push(t),
    rebuild: () => {},
  });
  const hero = all.at(HERO);
  const client = createInspectionClient((m, signal) => serveInspection(app)(m, signal));
  /** Frames of the Editor, which tells the documents of `asset.file_changes` unless not `told`, and the App. */
  const frames = async (n = 4, document = hero, told = true) => {
    for (let i = 0; i < n; i++) {
      const files = await client.call("asset.file_changes", { ...(cursor && { since: cursor }) });
      cursor = files.cursor;
      if (told) all.changed(files.paths);
      document.frame();
      await app.assets.settled();
      app.step(0);
      await new Promise((resolve) => setTimeout(resolve, 0));
    }
  };
  await frames();
  return {
    all,
    hero,
    main,
    sent,
    toasts,
    client,
    frames,
    /** Holds the calls of `method` until the answer is called. */
    hold(method: string) {
      const { promise, resolve } = Promise.withResolvers<void>();
      slow.set(method, promise);
      return () => {
        slow.delete(method);
        resolve();
      };
    },
    /** A write inside an Undo Group of its own. */
    commit: (n: number, document = hero) =>
      main.undo.group(
        () => `n = ${n}`,
        (group) => document.commit({ n }, group),
      ),
    /** Another client writes the file. */
    agent: (json: JsonObject, path = HERO) => client.call("asset.write", { path, json }),
    file: async (path = HERO) => (await client.call("asset.read", { path })).json,
    info: () => client.call("asset.info", { ref: REF }),
    /** Another App takes main's place, with `n` in its file. */
    async replace(n: number) {
      await main.cache.pull();
      app = await appWith(n);
      await main.cache.pull();
    },
  };
}

test("a document shows what its file holds, and why a file cannot be read", async () => {
  const { all, hero, frames, agent } = await documents();
  expect(hero.doc).toEqual({ n: 1 });
  expect(hero).toMatchObject({ state: "saved", error: undefined, editable: true });
  const none = all.at("none.game.thing.toml");
  await frames(4, none);
  expect(none.doc).toBeUndefined();
  expect(none.error).toBeDefined();
  await agent({ n: 3 }, "none.game.thing.toml");
  await frames(4, none);
  expect(none).toMatchObject({ doc: { n: 3 }, error: undefined });
  expect(all.at("model.glb#thing").editable).toBe(false);
});

test("a file another client changed shows; the Editor's own writes are not read as changes", async () => {
  const { hero, main, frames, agent, commit } = await documents();
  await agent({ n: 5 });
  await frames();
  expect(hero.doc).toEqual({ n: 5 });
  const mine = { n: 6, note: "mine" };
  await commit(6);
  await main.undo.group(
    () => "",
    (group) => hero.commit(mine, group),
  );
  await frames();
  expect(hero.doc).toBe(mine);
});

test("a file changed during a drag is read once the drag is dropped, not before", async () => {
  const { hero, frames, agent } = await documents();
  hero.preview({ n: 2 });
  await frames();
  await agent({ n: 5 });
  await frames();
  expect(hero).toMatchObject({ doc: { n: 2 }, file: { n: 1 }, state: "previewing" });
  await hero.revert();
  await frames();
  expect(hero).toMatchObject({ doc: { n: 5 }, state: "saved" });
});

test("a read that an edit overtakes is dropped", async () => {
  const { all, hero, frames, agent, hold, info } = await documents();
  await agent({ n: 5 });
  // The App has it in effect before the read, which the Host then answers late.
  await frames(2, hero, false);
  const go = hold("asset.read");
  all.changed([HERO]);
  await frames(2);
  hero.preview({ n: 2 });
  go();
  await frames();
  expect(hero).toMatchObject({ doc: { n: 2 }, file: { n: 1 } });
  await hero.revert();
  await frames();
  expect(hero.doc).toEqual({ n: 5 });
  expect((await info()).previewed).toBeUndefined();
});

test("a drag's previews go one at a time, the latest waiting; its write comes after and drops what waits", async () => {
  const { hero, frames, sent, hold, commit, info, file } = await documents();
  const go = hold("asset.preview");
  for (const n of [2, 3, 4]) {
    hero.preview({ n });
    await frames(1);
  }
  expect(hero.doc).toEqual({ n: 4 });
  expect(sent.filter((m) => m === "asset.preview")).toHaveLength(1);
  const written = commit(5);
  expect(hero).toMatchObject({ doc: { n: 5 }, file: { n: 5 } });
  go();
  await written;
  await frames();
  expect(sent.filter((m) => m === "asset.preview")).toHaveLength(1);
  expect(await file()).toEqual({ n: 5 });
  expect(await info()).not.toHaveProperty("previewed");
  expect(hero.state).toBe("saved");
});

test("the App gets the latest of the previews that waited, unless the drag was dropped", async () => {
  const { hero, frames, sent, hold, info } = await documents();
  let go = hold("asset.preview");
  for (const n of [2, 3, 4]) {
    hero.preview({ n });
    await frames(1);
  }
  go();
  await frames();
  expect(sent.filter((m) => m === "asset.preview")).toHaveLength(2);
  expect(await info()).toMatchObject({ previewed: true, details: { n: 4 } });

  go = hold("asset.preview");
  for (const n of [5, 6]) {
    hero.preview({ n });
    await frames(1);
  }
  const dropped = hero.revert();
  go();
  await dropped;
  await frames();
  expect(sent.filter((m) => m === "asset.preview")).toHaveLength(3);
  expect(await info()).not.toHaveProperty("previewed");
});

test("a drag begun while a write lands shows in the App after it", async () => {
  const { hero, frames, hold, commit, info } = await documents();
  const go = hold("asset.preview");
  hero.preview({ n: 2 });
  await frames(1);
  hero.preview({ n: 3 });
  const written = commit(4);
  hero.preview({ n: 5 });
  go();
  await written;
  await frames();
  expect(await info()).toMatchObject({ previewed: true, details: { n: 5 } });
  expect(hero).toMatchObject({ doc: { n: 5 }, file: { n: 4 } });
});

test("writes that overlap land in order, each its own Undo Group, which go back and forth without a conflict", async () => {
  const { hero, main, commit, file } = await documents();
  await Promise.all([commit(2), commit(3), commit(4)]);
  expect(await file()).toEqual({ n: 4 });
  for (const [back, n] of [
    [true, 3],
    [true, 2],
    [true, 1],
    [false, 2],
    [false, 3],
    [false, 4],
  ]) {
    await (back ? main.undo.undo() : main.undo.redo());
    expect(await file()).toEqual({ n });
    expect(hero.doc).toEqual({ n });
  }
});

test("an undo puts back what the file held, its JSON and not the Panel's reading of it", async () => {
  const { hero, frames, main, agent, file } = await documents();
  await agent({ n: 1, hidden: true });
  await frames();
  expect(hero.doc).toEqual({ n: 1 });
  await main.undo.group(
    () => "",
    (group) => hero.commit({ n: 2 }, group),
  );
  expect(await file()).toEqual({ n: 2 });
  await main.undo.undo();
  expect(await file()).toEqual({ n: 1, hidden: true });
});

test("an undo over another client's change conflicts, unless forced; keys in another order are no change", async () => {
  const { hero, main, frames, agent, file } = await documents();
  await main.undo.group(
    () => "",
    (group) => hero.commit({ n: 2, note: "a", tags: { x: 1, y: 2 } }, group),
  );
  await agent({ tags: { y: 2, x: 1 }, note: "a", n: 2 });
  await main.undo.undo();
  expect(await file()).toEqual({ n: 1 });
  await agent({ n: 9 });
  await expect(main.undo.redo()).rejects.toMatchObject({ kind: "icicle.conflict" });
  await frames();
  expect(hero.doc).toEqual({ n: 9 });
  await main.undo.redo(true);
  expect(hero.doc).toEqual({ n: 2, note: "a", tags: { x: 1, y: 2 } });
});

test("a write over a change not seen yet conflicts: it tells so, and shows what the other client wrote", async () => {
  const { hero, main, frames, toasts, agent, commit, file } = await documents();
  await agent({ n: 9 });
  await commit(3);
  // The refused write found the change; nothing else told of it.
  await frames(4, hero, false);
  expect(await file()).toEqual({ n: 9 });
  expect(hero).toMatchObject({ doc: { n: 9 }, state: "failed" });
  expect(toasts.map((t) => [t.text(enUS), t.detail])).toEqual([
    ["Couldn't save “hero”.", '"hero.game.thing.toml" changed since this edit.'],
  ]);
  expect(main.undo.depth).toBe(0);
  await commit(4);
  expect(await file()).toEqual({ n: 4 });
  expect(hero.state).toBe("saved");
});

test("a write that fails shows the file again, in the App too, and nothing goes on the stack", async () => {
  const { hero, main, frames, toasts, commit, info } = await documents();
  hero.preview({ n: 2 });
  await frames();
  expect(await info()).toMatchObject({ previewed: true, details: { n: 2 } });
  await commit(-1);
  expect(hero.doc).toEqual({ n: 1 });
  expect(hero.state).toBe("failed");
  await frames();
  expect(await info()).toMatchObject({ details: { n: 1 } });
  expect(await info()).not.toHaveProperty("previewed");
  expect(toasts).toHaveLength(1);
  expect(main.undo.depth).toBe(0);
});

test("a write after a failed one is undone to what the file held, never to what did not land", async () => {
  const { hero, main, commit, file } = await documents();
  await Promise.all([commit(-1), commit(3)]);
  expect(hero).toMatchObject({ doc: { n: 3 }, state: "saved" });
  await main.undo.undo();
  expect(await file()).toEqual({ n: 1 });
  expect(hero.doc).toEqual({ n: 1 });
});

test("a write that rejects shows no Toast when it fails, and one that lands tells of its undo and redo", async () => {
  const { hero, main, toasts } = await documents();
  const told: string[] = [];
  const write = (n: number) =>
    main.undo.group(
      () => "",
      (group) =>
        hero.commit({ n }, group, {
          rejects: true,
          undone: () => told.push(`undone ${n}`),
          redone: () => told.push(`redone ${n}`),
        }),
    );
  await write(2);
  await main.undo.undo();
  await main.undo.redo();
  expect(told).toEqual(["undone 2", "redone 2"]);
  await expect(write(-1)).rejects.toThrow("negative");
  expect(toasts).toEqual([]);
});

test("a write that lands once another document shows is undone in its own file", async () => {
  const { all, hero, main, frames, hold, commit, file } = await documents();
  const go = hold("asset.write");
  const written = commit(2);
  const other = all.at("other.game.thing.toml");
  await frames(4, other);
  go();
  await written;
  await commit(7, other);
  await main.undo.undo();
  await main.undo.undo();
  expect([await file(), await file("other.game.thing.toml")]).toEqual([{ n: 1 }, { n: 1 }]);
  expect(hero.doc).toEqual({ n: 1 });
});

test("a document is read from the App that takes main's place, which counts its generations anew", async () => {
  const { hero, frames, commit, replace, agent } = await documents();
  await replace(7);
  await frames();
  expect(hero.doc).toEqual({ n: 7 });
  for (const n of [2, 3, 4]) await commit(n);
  await replace(1);
  await frames();
  expect(hero.doc).toEqual({ n: 1 });
  await agent({ n: 5 });
  await frames();
  expect(hero.doc).toEqual({ n: 5 });
});
