import { cleanup, fireEvent, render, screen } from "@solidjs/testing-library";
import { afterEach, expect, test } from "vitest";
import { PropertyRow } from "./property-row.tsx";

afterEach(cleanup);

test("a property row's label names its field and shows the full name as its tooltip", () => {
  render(() => (
    <PropertyRow label="restitution" for="field-1">
      <input id="field-1" />
    </PropertyRow>
  ));
  expect(screen.getByLabelText("restitution").id).toBe("field-1");
  expect(screen.getByText("restitution").title).toBe("restitution");
});

test("a field's own name is marked as data, not to be translated", () => {
  render(() => (
    <PropertyRow label="restitution" translate="no">
      <input />
    </PropertyRow>
  ));
  expect(screen.getByText("restitution").getAttribute("translate")).toBe("no");
});

test("a number's label is where it is dragged from", () => {
  let drags = 0;
  render(() => (
    <PropertyRow label="speed" drag={() => drags++}>
      <input />
    </PropertyRow>
  ));
  fireEvent.pointerDown(screen.getByText("speed"));
  expect(drags).toBe(1);
});
