import { expect, test } from "vitest";
import { createFeed } from "./feed.ts";

/** A Feed of 3 that "a" to "e" were pushed to. */
function lettered() {
  const feed = createFeed<string>(3);
  for (const letter of ["a", "b", "c", "d", "e"]) feed.push(letter);
  return feed;
}

test("a Feed reads the records from a cursor on, and nothing twice", () => {
  const feed = createFeed<string>(3);
  expect(feed.read()).toEqual({ records: [], cursor: 0 });
  feed.push("a");
  feed.push("b");
  expect(feed.read()).toEqual({ records: ["a", "b"], cursor: 2 });
  expect(feed.read(1)).toEqual({ records: ["b"], cursor: 2 });
  expect(feed.read(2)).toEqual({ records: [], cursor: 2 });
});

test("a Feed keeps its newest records up to its capacity, between start and end", () => {
  const feed = lettered();
  expect([feed.start, feed.end]).toEqual([2, 5]);
  expect(feed.read(3)).toEqual({ records: ["d", "e"], cursor: 5 });
});

test("a cursor older than what a Feed keeps, and one past its end, read from the oldest record kept", () => {
  const feed = lettered();
  expect(feed.read(0)).toEqual({ records: ["c", "d", "e"], cursor: 5 });
  expect(feed.read(-1)).toEqual({ records: ["c", "d", "e"], cursor: 5 });
  expect(feed.read(6)).toEqual({ records: ["c", "d", "e"], cursor: 5 });
});

test("a limit stops a read's cursor after the last record given, and a filter passes over the others", () => {
  const feed = lettered();
  expect(feed.read(0, 2)).toEqual({ records: ["c", "d"], cursor: 4 });
  expect(feed.read(0, 1, (r) => r > "c")).toEqual({ records: ["d"], cursor: 4 });
  expect(feed.read(0, 1, (r) => r > "x")).toEqual({ records: [], cursor: 5 });
});

test("pushing nothing uses up a cursor that gives no record", () => {
  const feed = createFeed<string>(2);
  feed.push("a");
  feed.push(undefined);
  expect(feed.read()).toEqual({ records: ["a"], cursor: 2 });
  feed.push("b");
  expect(feed.read()).toEqual({ records: ["b"], cursor: 3 });
});
