import { cleanup, fireEvent, render, screen } from "@solidjs/testing-library";
import { afterEach, expect, test, vi } from "vitest";
import { Button, IconButton } from "./button.tsx";

afterEach(cleanup);

test("a Button runs its action on a click", () => {
  const onClick = vi.fn();
  render(() => <Button onClick={onClick}>Save</Button>);
  fireEvent.click(screen.getByRole("button", { name: "Save" }));
  expect(onClick).toHaveBeenCalledOnce();
});

test("a disabled Button stays focusable but does nothing", () => {
  const onClick = vi.fn();
  render(() => (
    <Button disabled onClick={onClick}>
      Save
    </Button>
  ));
  const button = screen.getByRole("button", { name: "Save" });
  expect(button.getAttribute("aria-disabled")).toBe("true");
  expect((button as HTMLButtonElement).disabled).toBe(false);
  fireEvent.click(button);
  expect(onClick).not.toHaveBeenCalled();
});

test("an IconButton is named by its label, which is also its tooltip", () => {
  render(() => (
    <IconButton label="Spawn Entity">
      <svg />
    </IconButton>
  ));
  expect(screen.getByRole("button", { name: "Spawn Entity" }).title).toBe("Spawn Entity");
});

test("a toggle IconButton says whether it is on", () => {
  render(() => (
    <IconButton label="Local axes" pressed>
      <svg />
    </IconButton>
  ));
  expect(screen.getByRole("button", { name: "Local axes" }).getAttribute("aria-pressed")).toBe(
    "true",
  );
});
