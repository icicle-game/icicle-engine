import { cleanup, fireEvent, render, screen } from "@solidjs/testing-library";
import { afterEach, expect, test } from "vitest";
import { Checkbox } from "./checkbox.tsx";

afterEach(cleanup);

test("a Checkbox is a native checkbox that reports each change", () => {
  const changes: boolean[] = [];
  render(() => <Checkbox label="visible" checked={false} onChange={(v) => changes.push(v)} />);
  const box = screen.getByRole("checkbox", { name: "visible" }) as HTMLInputElement;
  expect(box.checked).toBe(false);
  fireEvent.click(box);
  expect(changes).toEqual([true]);
});

test("a Checkbox draws its tick as an icon", () => {
  const { container } = render(() => <Checkbox label="visible" checked onChange={() => {}} />);
  expect(container.querySelector("svg.lucide-check")).not.toBeNull();
});

test("a mixed Checkbox is indeterminate", () => {
  render(() => <Checkbox label="visible" checked={false} mixed onChange={() => {}} />);
  expect((screen.getByRole("checkbox") as HTMLInputElement).indeterminate).toBe(true);
});
