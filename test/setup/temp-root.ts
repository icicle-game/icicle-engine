/**
 * Gives a test run a temporary directory of its own, so it never looks at or removes what other
 * processes keep in the shared one. The run fails when it leaves something there, and the directory
 * goes when the run ends, also when a signal ends it.
 */
import { mkdtempSync, readdirSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

/** The environment variable `os.tmpdir()` follows, here and in child processes. */
export const tempVariable: string = process.platform === "win32" ? "TEMP" : "TMPDIR";

export function setup(): () => void {
  const root = mkdtempSync(join(tmpdir(), "icicle-tests-"));
  process.env[tempVariable] = root;
  // Not in the teardown, which runs while the browser still has its profile open in here.
  process.once("exit", () => rmSync(root, { recursive: true, force: true, maxRetries: 10 }));
  return () => {
    const left = readdirSync(root).filter((name) => name.startsWith("icicle-"));
    if (left.length > 0) {
      throw new Error(`The test run left temporary directories behind: ${left.join(", ")}`);
    }
  };
}
