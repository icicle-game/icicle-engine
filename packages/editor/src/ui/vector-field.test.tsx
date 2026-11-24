import { cleanup, fireEvent, render, screen } from "@solidjs/testing-library";
import { afterEach, expect, test } from "vitest";
import { VectorField } from "./vector-field.tsx";

afterEach(cleanup);

test("a vector shows a field per component, lettered by axis", () => {
  render(() => <VectorField label="translation" value={[1, 2, 3]} commit={() => {}} />);
  expect(screen.getByRole("group", { name: "translation" }).getAttribute("translate")).toBe("no");
  expect(
    ["translation[0]", "translation[1]", "translation[2]"].map(
      (name) => (screen.getByLabelText(name) as HTMLInputElement).value,
    ),
  ).toEqual(["1", "2", "3"]);
  expect(screen.getAllByText(/^[XYZW]$/).map((letter) => letter.textContent)).toEqual([
    "X",
    "Y",
    "Z",
  ]);
});

test("a quaternion's fourth component is W", () => {
  render(() => <VectorField label="rotation" value={[0, 0, 0, 1]} commit={() => {}} />);
  expect(screen.getByText("W")).toBeTruthy();
});

test("changing one component commits the whole vector with it changed", () => {
  const commits: number[][] = [];
  render(() => (
    <VectorField label="axis" value={[0, 1, 0]} commit={(value) => commits.push(value)} />
  ));
  const y = screen.getByLabelText("axis[2]") as HTMLInputElement;
  y.focus();
  y.value = "5";
  fireEvent.change(y);
  expect(commits).toEqual([[0, 1, 5]]);
});
