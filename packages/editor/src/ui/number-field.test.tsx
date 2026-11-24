import { cleanup, fireEvent, render, screen } from "@solidjs/testing-library";
import { createSignal, flush } from "solid-js";
import { afterEach, expect, test } from "vitest";
import { NumberField } from "./number-field.tsx";

afterEach(cleanup);

/** A field on `value` that takes each commit as its new value, as a field read back would. */
function field(value: number, extra: { integer?: boolean; invalidText?: string } = {}) {
  const commits: number[] = [];
  const [shown, setShown] = createSignal(value);
  render(() => (
    <NumberField
      label="speed"
      value={shown()}
      commit={(v) => {
        commits.push(v);
        setShown(v);
      }}
      {...extra}
    />
  ));
  const input = screen.getByLabelText("speed") as HTMLInputElement;
  return { input, commits, setShown };
}

/** Types `text` and presses `key`: Enter makes a change, as the browser does. */
const type = (input: HTMLInputElement, text: string, key = "Enter") => {
  input.focus();
  input.value = text;
  fireEvent.input(input);
  fireEvent.keyDown(input, { key });
  if (key === "Enter") fireEvent.change(input);
};

test("a number shows with at most three decimals and a point, whatever the locale", () => {
  const { input } = field(1.234567);
  expect(input.type).toBe("text");
  expect(input.value).toBe("1.235");
});

test("editing shows the number in full", () => {
  const { input } = field(1.234567);
  fireEvent.focus(input);
  flush();
  expect(input.value).toBe("1.234567");
});

test("Enter commits what is typed, worked out where it is arithmetic", () => {
  const { input, commits } = field(1);
  type(input, "2 * (3 + 0.5)");
  expect(commits).toEqual([7]);
});

test("Esc takes back what is typed and commits nothing", () => {
  const { input, commits } = field(1.5);
  type(input, "9", "Escape");
  expect(input.value).toBe("1.5");
  expect(commits).toEqual([]);
});

test("leaving the field commits what is typed; leaving it unchanged commits nothing", () => {
  const { input, commits } = field(1.234567);
  fireEvent.focus(input);
  flush();
  fireEvent.blur(input);
  expect(commits).toEqual([]);
  fireEvent.focus(input);
  input.value = "4";
  fireEvent.change(input);
  fireEvent.blur(input);
  expect(commits).toEqual([4]);
});

test("what is no number is marked invalid with the reason as its tooltip, and dropped on leaving", () => {
  const { input, commits } = field(2, { invalidText: "Not a number" });
  type(input, "two");
  flush();
  expect(commits).toEqual([]);
  expect(input.getAttribute("aria-invalid")).toBe("true");
  expect(input.title).toBe("Not a number");
  fireEvent.blur(input);
  flush();
  expect(input.value).toBe("2");
  expect(input.getAttribute("aria-invalid")).toBeNull();
});

test("an integer field takes no fraction", () => {
  const { input, commits } = field(2, { integer: true });
  type(input, "2.5");
  flush();
  expect(commits).toEqual([]);
  expect(input.getAttribute("aria-invalid")).toBe("true");
});

test("a new value from elsewhere shows when the field is not being edited", () => {
  const { input, setShown } = field(1);
  setShown(4.56789);
  flush();
  expect(input.value).toBe("4.568");
});

test("a click, never dragged, starts editing with the whole number selected", () => {
  const { input } = field(12.5);
  fireEvent.pointerDown(input, { clientX: 10 });
  dispatchEvent(new PointerEvent("pointerup", { clientX: 10 }));
  flush();
  expect(document.activeElement).toBe(input);
  expect([input.selectionStart, input.selectionEnd]).toEqual([0, "12.5".length]);
});

test("dragging the field or its axis letter changes the number", () => {
  const commits: number[] = [];
  render(() => <NumberField label="x" axis="x" value={1} commit={(v) => commits.push(v)} />);
  const letter = screen.getByText("X");
  fireEvent.pointerDown(letter, { clientX: 0 });
  dispatchEvent(new PointerEvent("pointermove", { clientX: 10 }));
  dispatchEvent(new PointerEvent("pointerup", { clientX: 10 }));
  fireEvent.pointerDown(screen.getByLabelText("x"), { clientX: 0 });
  dispatchEvent(new PointerEvent("pointermove", { clientX: 20 }));
  dispatchEvent(new PointerEvent("pointerup", { clientX: 20 }));
  expect(commits).toEqual([2, 3]);
});
