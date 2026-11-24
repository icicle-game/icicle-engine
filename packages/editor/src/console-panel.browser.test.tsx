// The Console laid out by Chromium: a new message scrolls into view.
import { cleanup, render, screen } from "@solidjs/testing-library";
import { flush } from "solid-js";
import { afterEach, expect, test } from "vitest";
import { consoleLog } from "./console-log.ts";
import { ConsolePanel } from "./console-panel.tsx";

afterEach(cleanup);

const bottom = (element: Element) => element.getBoundingClientRect().bottom;

test("a new message scrolls the list to its end", async () => {
  const log = consoleLog();
  render(() => (
    <div style={{ height: "120px" }}>
      <ConsolePanel log={log} />
    </div>
  ));
  const add = (n: number) =>
    log.push(
      ...Array.from({ length: n }, (_, i) => ({
        level: "info" as const,
        source: "s",
        message: `m${i}`,
      })),
    );
  add(1);
  flush();
  const list = screen.getByRole("log");
  for (let i = 0; i < 3; i++) {
    add(20);
    flush();
    await new Promise(requestAnimationFrame);
    const rows = list.querySelectorAll("[data-level]");
    expect(list.scrollHeight).toBeGreaterThan(list.clientHeight);
    expect(bottom(rows[rows.length - 1] as Element)).toBeLessThanOrEqual(bottom(list) + 1);
  }
});
