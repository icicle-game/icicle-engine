import { cleanup, fireEvent, render, screen } from "@solidjs/testing-library";
import { afterEach, expect, test } from "vitest";
import { Select } from "./select.tsx";

afterEach(cleanup);

test("a Select is a native select showing its value and reporting each pick", () => {
  const picks: string[] = [];
  render(() => (
    <Select label="mode" value="loop" onChange={(v) => picks.push(v)}>
      <option>once</option>
      <option>loop</option>
    </Select>
  ));
  const select = screen.getByRole("combobox", { name: "mode" }) as HTMLSelectElement;
  expect(select.value).toBe("loop");
  select.value = "once";
  fireEvent.change(select);
  expect(picks).toEqual(["once"]);
});

test("a disabled Select takes no pick", () => {
  render(() => (
    <Select label="mode" value="" disabled onChange={() => {}}>
      <option value="" />
    </Select>
  ));
  expect((screen.getByRole("combobox", { name: "mode" }) as HTMLSelectElement).disabled).toBe(true);
});
