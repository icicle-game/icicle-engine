import { cleanup, fireEvent, render, screen } from "@solidjs/testing-library";
import { afterEach, expect, test } from "vitest";
import { Slider } from "./slider.tsx";

afterEach(cleanup);

const slider = (values: number[]) =>
  render(() => (
    <Slider
      label="time"
      numberLabel="time value"
      min={0}
      max={2}
      value={0.5}
      onInput={(v) => values.push(v)}
    />
  ));

test("a Slider is a native range with a number field beside it, both on the same value", () => {
  slider([]);
  const range = screen.getByRole("slider", { name: "time" }) as HTMLInputElement;
  expect([range.min, range.max, range.value]).toEqual(["0", "2", "0.5"]);
  expect((screen.getByLabelText("time value") as HTMLInputElement).value).toBe("0.5");
});

test("moving the slider or typing a number reports the value, the typed one kept in range", () => {
  const values: number[] = [];
  slider(values);
  const range = screen.getByRole("slider", { name: "time" }) as HTMLInputElement;
  range.value = "1.25";
  fireEvent.input(range);
  const number = screen.getByLabelText("time value") as HTMLInputElement;
  number.focus();
  number.value = "9";
  fireEvent.change(number);
  expect(values).toEqual([1.25, 2]);
});
