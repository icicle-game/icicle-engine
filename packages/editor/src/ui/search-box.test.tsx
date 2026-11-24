import { cleanup, fireEvent, render, screen } from "@solidjs/testing-library";
import { createSignal, flush } from "solid-js";
import { afterEach, expect, test } from "vitest";
import { SearchBox } from "./search-box.tsx";

afterEach(cleanup);

function searchBox(initial: string) {
  const [query, setQuery] = createSignal(initial);
  let left = 0;
  render(() => (
    <SearchBox
      label="Filter Entities"
      clearLabel="Clear filter"
      placeholder="Filter"
      value={query()}
      onInput={setQuery}
      onLeave={() => left++}
    />
  ));
  const input = screen.getByRole("searchbox", { name: "Filter Entities" }) as HTMLInputElement;
  return { input, query, left: () => left };
}

test("typing reports the query at once", () => {
  const { input, query } = searchBox("");
  input.value = "lamp";
  fireEvent.input(input);
  flush();
  expect(query()).toBe("lamp");
  expect(input.placeholder).toBe("Filter");
});

test("a clear button shows only while there is a query, and clears it", () => {
  const { query } = searchBox("lamp");
  fireEvent.click(screen.getByRole("button", { name: "Clear filter" }));
  flush();
  expect(query()).toBe("");
  expect(screen.queryByRole("button", { name: "Clear filter" })).toBeNull();
});

test("Esc clears the query first, and on an empty box hands focus back", () => {
  const { input, query, left } = searchBox("lamp");
  fireEvent.keyDown(input, { key: "Escape" });
  flush();
  expect([query(), input.value, left()]).toEqual(["", "", 0]);
  fireEvent.keyDown(input, { key: "Escape" });
  expect(left()).toBe(1);
});
