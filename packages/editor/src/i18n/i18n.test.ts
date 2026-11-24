import { createMemo, createRoot, flush } from "@solidjs/signals";
import { afterEach, expect, test } from "vitest";
import type { Messages } from "./en-US.ts";
import { fmt, locale, m, setLocale } from "./i18n.ts";

afterEach(async () => {
  await setLocale("en-US");
  flush();
});

test("messages take typed parameters and pick plural forms by the catalog's locale", () => {
  expect(m().entityTree.selected({ count: 1 })).toBe("1 entity selected");
  expect(m().entityTree.selected({ count: 1200 })).toBe("1,200 entities selected");
  expect(m().inspector.missingComponents({ names: ["Mesh", "Light"] })).toBe(
    "Missing components: Mesh and Light",
  );
});

test("switching the locale re-runs only the computations that read a message", async () => {
  // A command registry keeps message selectors, not strings, so titles follow the locale.
  const commands = [
    { id: "scene.save", title: (msg: Messages) => msg.commands.save },
    { id: "app.play", title: (msg: Messages) => msg.commands.play },
  ];
  let runs = 0;
  const titles = createRoot(() =>
    createMemo(() => {
      runs++;
      return commands.map((command) => command.title(m()));
    }),
  );
  expect(titles()).toEqual(["Save Scene", "Play"]);

  await setLocale("zh-CN");
  flush();
  expect(locale()).toBe("zh-CN");
  expect(titles()).toEqual(["保存场景", "运行"]);
  expect(m().entityTree.selected({ count: 1200 })).toBe("已选择 1,200 个实体");
  expect(runs).toBe(2);
});

test("numbers and lists format for the active locale", async () => {
  await setLocale("zh-CN");
  flush();
  expect(fmt().number(16.6667, { maximumFractionDigits: 2 })).toBe("16.67");
  expect(fmt().list(["Mesh", "Light"])).toBe("Mesh和Light");
});

test("rich text messages hand their marked-up parts to a renderer the caller supplies", () => {
  const parts = m().inspector.removeComponent({
    name: "Mesh",
    strong: (text) => ({ strong: text }),
  });
  expect(parts).toEqual(["Remove ", { strong: "Mesh" }, " from this entity?"]);
});

test("the pseudo locale accents and lengthens every message and keeps parameters working", async () => {
  await setLocale("en-XA");
  flush();
  expect(m().commands.play).toMatch(/^\[Ƥĺàý ~+\]$/);
  expect(m().entityTree.selected({ count: 2 })).toMatch(/^\[2 éñţîţîéš šéĺéçţéð ~+\]$/);
});

test("a later locale switch wins over an earlier one still loading", async () => {
  const first = setLocale("zh-CN");
  const second = setLocale("en-US");
  await Promise.all([first, second]);
  flush();
  expect(locale()).toBe("en-US");
});

// Each @ts-expect-error below fails `pnpm typecheck` if the line ever compiles.
test("keys, parameters and catalog shape are checked by tsc", () => {
  const check = () => {
    // @ts-expect-error an unknown key
    m().commands.sav;
    // @ts-expect-error a missing parameter
    m().entityTree.selected({});
    // @ts-expect-error a parameter of the wrong type
    m().entityTree.selected({ count: "3" });
    // @ts-expect-error a catalog missing a message
    const partial: Messages["commands"] = { save: "Speichern" };
    // @ts-expect-error a translation reading a parameter the message does not pass
    const wrong: Messages["entityTree"]["selected"] = (p: { total: number }) => `${p.total}`;
    return [partial, wrong];
  };
  expect(check).toBeTypeOf("function");
});
