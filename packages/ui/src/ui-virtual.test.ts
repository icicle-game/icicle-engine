import { describe, expect, test } from "vitest";
import { type UiNode, UiTree, virtualGrid, virtualList } from "./ui-tree.ts";

/** A 100 x 100 box at the origin holding `list`. */
function host(list: UiNode): UiTree {
  return new UiTree(
    {
      style: { flexDirection: "column", alignItems: "start" },
      children: [list],
    },
    200,
    200,
  );
}

const shownRows = (tree: UiTree, prefix: string): number[] =>
  tree.paintList
    .filter((e) => e.parent?.id === prefix && e.key.startsWith("item"))
    .map((e) => Number(e.key.slice(4)));

describe("virtual list", () => {
  const big = (built: number[]) =>
    virtualList({
      key: "log",
      count: 10_000,
      rowHeight: 20,
      style: { width: 100, height: 100 },
      row: (i) => {
        built.push(i);
        return { key: `item${i}`, style: { background: [1, 1, 1, 1] } };
      },
    });

  test("only the visible rows and six more each way are built for 10,000 items", () => {
    const built: number[] = [];
    const tree = host(big(built));
    tree.layout();
    tree.scrollTo("root/log", 0, 100_000);
    tree.layout();
    // 100 px shows rows 5000-5004; the overscan adds 4994-4999 and 5005-5010.
    expect(shownRows(tree, "root/log")).toEqual(Array.from({ length: 17 }, (_, i) => 4994 + i));
    expect(built.length).toBeLessThan(40);
  });

  test("rows sit at index times rowHeight and the content is count times rowHeight", () => {
    const tree = host(big([]));
    tree.layout();
    tree.scrollTo("root/log", 0, 1000);
    tree.layout();
    expect(tree.findLayout("root/log")?.scrollHeight).toBe(200_000);
    expect(tree.findLayout("root/log/item52")).toMatchObject({
      x: 0,
      y: 40,
      width: 100,
      height: 20,
    });
  });

  test("rows sit inside the list's padding, which the content height counts", () => {
    const tree = host(
      virtualList({
        key: "list",
        count: 3,
        rowHeight: 20,
        style: { width: 100, height: 100, padding: [4, 6] },
        row: (i) => ({ key: `item${i}` }),
      }),
    );
    tree.layout();
    tree.layout();
    expect(tree.findLayout("root/list/item0")).toMatchObject({ x: 6, y: 4, width: 88, height: 20 });
    expect(tree.findLayout("root/list/item2")?.y).toBe(44);
  });

  test("scrolling within the built range reuses the rows it built", () => {
    const built: number[] = [];
    const tree = host(big(built));
    tree.layout();
    const row3 = tree.findNode("root/log/item3");
    const count = built.length;
    tree.scrollTo("root/log", 0, 20);
    tree.layout();
    expect(tree.findNode("root/log/item3")).toBe(row3);
    // One new row came into the overscan at the bottom.
    expect(built.length - count).toBe(1);
  });
});

describe("virtual grid", () => {
  test("cells fill as many columns as fit and only visible rows of cells are built", () => {
    const built: number[] = [];
    const tree = host(
      virtualGrid({
        key: "assets",
        count: 1000,
        cellWidth: 30,
        cellHeight: 30,
        gap: 10,
        style: { width: 100, height: 100 },
        cell: (i) => {
          built.push(i);
          return { key: `item${i}` };
        },
      }),
    );
    tree.layout();
    // 100 px fits two 30 px columns with a 10 px gap; 500 rows of 40 px, less the last gap.
    expect(tree.findLayout("root/assets")?.scrollHeight).toBe(19_990);
    expect(tree.findLayout("root/assets/item5")).toMatchObject({
      x: 40,
      y: 80,
      width: 30,
      height: 30,
    });
    // Rows 0-2 show, two more overscan: ten cells.
    expect(shownRows(tree, "root/assets")).toEqual(Array.from({ length: 10 }, (_, i) => i));
    expect(Math.max(...built)).toBeLessThan(20);
  });
});
