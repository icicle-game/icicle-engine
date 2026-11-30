import { expect, test } from "vitest";
import { rankCommands } from "./rank.ts";

const entry = (id: string, label: string, english = label) => ({ id, label, english });
const entries = [
  entry("view.theme", "View: Change Theme…"),
  entry("scene.save", "File: Save Scene"),
  entry("scene.save-as", "File: Save Scene As…"),
  entry("view.save-layout", "Window: Save Layout As…"),
  entry("entity.create-empty", "Entity: Create Empty Entity"),
];

test("with no query, the recently run commands come first, newest first, then the rest by category and title", () => {
  expect(rankCommands("", entries, ["scene.save-as", "gone.command", "view.theme"])).toEqual({
    recent: [
      { id: "scene.save-as", positions: [] },
      { id: "view.theme", positions: [] },
    ],
    rest: [
      { id: "entity.create-empty", positions: [] },
      { id: "scene.save", positions: [] },
      { id: "view.save-layout", positions: [] },
    ],
  });
  const many = Array.from({ length: 10 }, (_, i) => entry(`view.c${i}`, `View: C${i}`));
  expect(
    rankCommands(
      "",
      many,
      many.map((e) => e.id),
    ).recent,
  ).toHaveLength(8);
});

test("a query ranks by score, then shorter label, and highlights the label's matched characters", () => {
  expect(rankCommands("save", entries, [])).toEqual({
    recent: [],
    rest: [
      { id: "scene.save", positions: [6, 7, 8, 9] },
      { id: "scene.save-as", positions: [6, 7, 8, 9] },
      { id: "view.save-layout", positions: [8, 9, 10, 11] },
    ],
  });
});

test("the six most recent commands get a bonus of 6 down to 1", () => {
  const ids = (recent: string[]) => rankCommands("save", entries, recent).rest.map((r) => r.id);
  expect(ids(["view.save-layout"])[0]).toBe("view.save-layout");
  const older = ["a.a", "a.b", "a.c", "a.d", "a.e", "a.f", "view.save-layout"];
  expect(ids(older)[0]).toBe("scene.save");
});

test("a command matches by its English label at 1 less and by its id at 3 less, without highlights", () => {
  const zh = [
    entry("scene.save", "文件: 保存场景", "File: Save Scene"),
    entry("view.theme", "视图: 更改主题…", "View: Change Theme…"),
  ];
  expect(rankCommands("save", zh, []).rest).toEqual([{ id: "scene.save", positions: [] }]);
  expect(rankCommands("view.th", zh, []).rest).toEqual([{ id: "view.theme", positions: [] }]);
  expect(rankCommands("主题", zh, []).rest).toEqual([{ id: "view.theme", positions: [6, 7] }]);
});
