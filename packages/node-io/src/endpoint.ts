import { readFile, rm } from "node:fs/promises";
import { join, resolve } from "node:path";
import { type EndpointFile, endpointFile, IcicleError, type Optional } from "@icicle-engine/core";
import { rootFs } from "./fs.ts";

/** Extracts `url` from a JSON-encoded Endpoint File, or undefined when missing or malformed. */
function parseEndpointUrl(text: string): Optional<string> {
  try {
    const parsed: unknown = JSON.parse(text);
    if (typeof parsed === "object" && parsed !== null && "url" in parsed) {
      const value = (parsed as { url: unknown }).url;
      return typeof value === "string" && value.length > 0 ? value : undefined;
    }
  } catch {
    // Corrupt Endpoint File: treat as missing rather than crashing.
  }
  return undefined;
}

const disconnectedHint =
  "Start the Editor, a dev server or icicle serve --http on the Project, or give the url.";

/**
 * `url` with a leading `auto` swapped for the endpoint in the Endpoint File of the Project
 * directory `project`: `auto` for the latest App, `auto/<appId>` for one. Any other url is as given.
 */
export async function endpointUrl(url: string, project: string): Promise<string> {
  const auto = /^auto(\/.*)?$/.exec(url);
  if (!auto) return url;
  const file = join(resolve(project), endpointFile);
  const text = await readFile(file, "utf8").catch((e: NodeJS.ErrnoException) => {
    throw new IcicleError(
      "icicle.disconnected",
      `No server of the Project is running: ${e.message}`,
      { hint: disconnectedHint },
    );
  });
  const base = parseEndpointUrl(text);
  if (base === undefined) {
    throw new IcicleError("icicle.disconnected", `The Endpoint File "${file}" has no valid url.`, {
      hint: disconnectedHint,
    });
  }
  return `${base}${auto[1] ?? ""}`;
}

export interface EndpointFileOptions {
  /** Called on write failure instead of rejecting `write()`; omit to let `write()` reject. */
  readonly onError?: (error: Error) => void;
}

export interface EndpointFileHandle {
  /** Atomically writes the Endpoint File, serialized in call order. */
  write(url: string, apps: readonly string[]): Promise<void>;
  /**
   * Waits for queued writes and removes the Endpoint File unless another server has written a
   * different url since. Ignores missing or corrupt files instead of throwing.
   */
  close(): Promise<void>;
}

/**
 * Manages the Endpoint File of the Project at `root` with serialized atomic writes and fault-tolerant
 * cleanup on close.
 */
export function createEndpointFile(
  root: string,
  options: EndpointFileOptions = {},
): EndpointFileHandle {
  const top = resolve(root);
  const fs = rootFs(top, { label: "Project root" });
  const file = join(top, endpointFile);
  let currentUrl: Optional<string>;
  let closed = false;
  let queue: Promise<void> = Promise.resolve();

  return {
    write(url, apps) {
      if (closed) return Promise.resolve();
      currentUrl = url;
      const record: EndpointFile = { format: "icicle.endpoint@1", url, apps: [...apps] };
      const bytes = new TextEncoder().encode(`${JSON.stringify(record, null, 2)}\n`);
      const run = queue.then(async () => {
        if (closed) return;
        await fs.write(endpointFile, bytes);
      });
      if (options.onError) {
        const onError = options.onError;
        queue = run.catch((e: unknown) => {
          onError(e instanceof Error ? e : new Error(String(e)));
        });
        return queue;
      }
      queue = run.catch(() => {});
      return run;
    },
    async close() {
      const ours = currentUrl;
      currentUrl = undefined;
      closed = true;
      await queue;
      if (ours === undefined) return;
      const now = await readFile(file, "utf8").catch(() => undefined);
      if (now !== undefined && parseEndpointUrl(now) === ours) {
        await rm(file, { force: true });
      }
    },
  };
}
