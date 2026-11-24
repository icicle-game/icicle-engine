import { cleanup, fireEvent, render, screen } from "@solidjs/testing-library";
import { flush } from "solid-js";
import { afterEach, expect, test } from "vitest";
import { ColorField } from "./color-field.tsx";

afterEach(cleanup);

function colorField(value: number[]) {
  const commits: number[][] = [];
  render(() => (
    <ColorField
      label="tint"
      swatchLabel="Edit tint channels"
      invalidText="Not a color"
      value={value}
      commit={(v) => commits.push(v)}
    />
  ));
  const hex = screen.getByLabelText("tint") as HTMLInputElement;
  return { hex, commits };
}

const enter = (input: HTMLInputElement, text: string) => {
  input.focus();
  input.value = text;
  fireEvent.change(input);
};

test("a color shows as hex, with alpha only where it has one", () => {
  expect(colorField([1, 0.5, 0]).hex.value).toBe("#ff8000");
  cleanup();
  expect(colorField([0, 0, 1, 0.5]).hex.value).toBe("#0000ff80");
});

test("typed hex commits as components from 0 to 1, keeping the alpha it leaves out", () => {
  const { hex, commits } = colorField([0, 0, 0, 0.5]);
  enter(hex, "#ff0000");
  enter(hex, "00FF00CC");
  expect(commits).toEqual([
    [1, 0, 0, 0.5],
    [0, 1, 0, 0.8],
  ]);
});

test("text that is no hex color is marked invalid and commits nothing", () => {
  const { hex, commits } = colorField([0, 0, 0]);
  enter(hex, "#12");
  flush();
  expect(commits).toEqual([]);
  expect(hex.getAttribute("aria-invalid")).toBe("true");
  expect(hex.title).toBe("Not a color");
});

test("the swatch opens a number field for each channel", () => {
  const { commits } = colorField([1, 0.5, 0]);
  const swatch = screen.getByRole("button", { name: "Edit tint channels" });
  expect(swatch.getAttribute("aria-expanded")).toBe("false");
  expect(screen.queryByLabelText("tint[0]")).toBeNull();
  fireEvent.click(swatch);
  flush();
  expect(swatch.getAttribute("aria-expanded")).toBe("true");
  expect(screen.queryAllByText(/^[XYZW]$/)).toEqual([]);
  const green = screen.getByLabelText("tint[1]") as HTMLInputElement;
  expect(green.value).toBe("0.5");
  enter(green, "0.25");
  expect(commits).toEqual([[1, 0.25, 0]]);
});
