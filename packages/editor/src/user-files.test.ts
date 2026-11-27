import { afterEach, expect, test } from "vitest";
import { setLocale } from "./i18n/i18n.ts";
import { type UserFileName, type UserFileStore, userFiles } from "./user-files.ts";

afterEach(async () => {
  await setLocale("en-US");
});

/** Files in memory, whose loads and saves each take a turn of the event loop, as fetches do. */
function memoryStore(files: Partial<Record<UserFileName, string>> = {}) {
  const tick = () => new Promise((resolve) => setTimeout(resolve));
  const saves: string[] = [];
  const store: UserFileStore = {
    async load(name) {
      await tick();
      return files[name];
    },
    async save(name, text) {
      await tick();
      files[name] = text;
      saves.push(name);
    },
  };
  return { files, saves, store };
}

function reports() {
  const messages: string[] = [];
  return { messages, report: (e: Error) => void messages.push(e.message) };
}

test("a missing file reads as an empty table, and a written one as its TOML", async () => {
  const { store } = memoryStore({
    "settings.toml": 'theme = "light"\n[viewport.snap]\nmove = 0.5\n',
  });
  const files = userFiles(store, reports().report);
  expect(await files.read("keymap.toml")).toEqual({});
  expect(await files.read("settings.toml")).toEqual({
    theme: "light",
    viewport: { snap: { move: 0.5 } },
  });
});

test("an update changes the file's latest text and keeps what it does not touch", async () => {
  const { files, store } = memoryStore({ "settings.toml": 'theme = "light"\n' });
  const prefs = userFiles(store, reports().report);
  await prefs.read("settings.toml");
  // Another Editor writes the file after this one has read it.
  files["settings.toml"] = 'theme = "light"\nlocale = "zh-CN"\n';
  await prefs.update("settings.toml", (doc) => {
    doc.theme = "dark";
  });
  expect(await prefs.read("settings.toml")).toEqual({ theme: "dark", locale: "zh-CN" });
});

test("updates of one file made at once each keep the other's change", async () => {
  const { store } = memoryStore();
  const prefs = userFiles(store, reports().report);
  await Promise.all([
    prefs.update("keymap.toml", (doc) => {
      doc.a = 1;
    }),
    prefs.update("keymap.toml", (doc) => {
      doc.b = 2;
    }),
  ]);
  expect(await prefs.read("keymap.toml")).toEqual({ a: 1, b: 2 });
});

test("a file that is not TOML reads as empty, is never written over, and says why", async () => {
  const text = 'theme = "light"\nbroken = [\n';
  const { files, saves, store } = memoryStore({ "settings.toml": text });
  const { messages, report } = reports();
  const prefs = userFiles(store, report);
  expect(await prefs.read("settings.toml")).toEqual({});
  await prefs.update("settings.toml", (doc) => {
    doc.theme = "dark";
  });
  expect(files["settings.toml"]).toBe(text);
  expect(saves).toEqual([]);
  expect(messages).toHaveLength(2);
  for (const message of messages) {
    expect(message).toMatch(/^settings\.toml couldn't be read \(3:1 .+\)\. Changes to it won't/);
  }
});

test("a save that fails is reported", async () => {
  const { store } = memoryStore();
  const { messages, report } = reports();
  const prefs = userFiles(
    { ...store, save: () => Promise.reject(new Error("403 Forbidden")) },
    report,
  );
  await prefs.update("layouts.toml", (doc) => {
    doc.layouts = [];
  });
  expect(messages).toEqual(["Saving layouts.toml failed: 403 Forbidden"]);
});

test("readDeferred holds a parse error until reportError runs in the active locale, reporting at most once", async () => {
  const { store } = memoryStore({ "settings.toml": "broken = [\n" });
  const { messages, report } = reports();
  const prefs = userFiles(store, report);
  const { doc, reportError } = await prefs.readDeferred("settings.toml");
  expect(doc).toEqual({});
  expect(messages).toEqual([]);
  expect(reportError).toBeDefined();

  await setLocale("zh-CN");
  reportError?.();
  reportError?.();
  expect(messages).toHaveLength(1);
  expect(messages[0]).toMatch(/^settings\.toml 无法读取（2:1 .+）。/);
});

test("errors reported before reportTo is attached are flushed once when a reporter connects", async () => {
  const { store } = memoryStore({ "settings.toml": "broken = [\n" });
  const prefs = userFiles(store);
  await prefs.read("settings.toml");

  const first = reports();
  prefs.reportTo(first.report);
  expect(first.messages).toHaveLength(1);
  expect(first.messages[0]).toMatch(/^settings\.toml couldn't be read/);

  const second = reports();
  prefs.reportTo(second.report);
  expect(second.messages).toEqual([]);

  await prefs.read("settings.toml");
  expect(first.messages).toHaveLength(1);
  expect(second.messages).toHaveLength(1);
});
