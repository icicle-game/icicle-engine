import { cleanup, render, screen } from "@solidjs/testing-library";
import { afterEach, expect, test } from "vitest";
import { Banner } from "./banner.tsx";
import { EmptyLine, EmptyState } from "./empty-state.tsx";
import { FieldError } from "./field-error.tsx";

afterEach(cleanup);

test("an empty state shows its icon, title, hint and one action", () => {
  const { container } = render(() => (
    <EmptyState icon={<svg data-icon />} title="No Entities" hint="Spawn one with +">
      <button type="button">Spawn</button>
    </EmptyState>
  ));
  expect(container.querySelector("[data-icon]")).not.toBeNull();
  expect(screen.getByText("No Entities")).toBeTruthy();
  expect(screen.getByText("Spawn one with +")).toBeTruthy();
  expect(screen.getByRole("button", { name: "Spawn" })).toBeTruthy();
});

test("a one-line empty state is its text alone", () => {
  const { container } = render(() => <EmptyLine>No messages.</EmptyLine>);
  expect(container.textContent).toBe("No messages.");
});

test("an error banner is an alert with an error icon, its text and its actions", () => {
  const { container } = render(() => (
    <Banner tone="error" actions={<button type="button">Retry</button>}>
      The import failed.
    </Banner>
  ));
  expect(screen.getByRole("alert").textContent).toContain("The import failed.");
  expect(container.querySelector("svg.lucide-circle-x")).not.toBeNull();
  expect(screen.getByRole("button", { name: "Retry" })).toBeTruthy();
});

test("a banner that asks is an alert dialog with a warning icon", () => {
  const { container } = render(() => (
    <Banner tone="warning" role="alertdialog">
      Keep the recovered World?
    </Banner>
  ));
  expect(screen.getByRole("alertdialog").textContent).toContain("Keep the recovered World?");
  expect(container.querySelector("svg.lucide-triangle-exclamation-point")).not.toBeNull();
});

test("a field's error is the line its field is described by", () => {
  render(() => (
    <>
      <input aria-label="speed" aria-invalid="true" aria-describedby="speed-error" />
      <FieldError id="speed-error">Must be a number</FieldError>
    </>
  ));
  const input = screen.getByLabelText("speed");
  const line = input.ownerDocument.getElementById(input.getAttribute("aria-describedby") ?? "");
  expect(line?.textContent).toBe("Must be a number");
  expect(line?.querySelector("svg.lucide-circle-x")).not.toBeNull();
});
