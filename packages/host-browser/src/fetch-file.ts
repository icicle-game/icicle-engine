import { NotFoundError } from "@icicle-engine/core";

/**
 * The bytes of the file at `url`, named `path` in errors; a missing file fails the read with a
 * NotFoundError.
 */
export async function fetchFile(
  url: URL,
  path: string,
  init?: RequestInit,
  fetchFn: typeof globalThis.fetch = globalThis.fetch,
): Promise<Uint8Array> {
  const response = await fetchFn(url, init);
  if (!response.ok) {
    const Failure = response.status === 404 ? NotFoundError : Error;
    throw new Failure(
      `"${path}" could not be fetched: ${response.status} ${response.statusText}`.trimEnd(),
    );
  }
  // A server with an SPA fallback, like Vite's, answers a missing file with its page.
  if (!/\.html?$/.test(path) && response.headers.get("content-type")?.startsWith("text/html")) {
    throw new NotFoundError(`"${path}" could not be fetched: the server sent an HTML page`);
  }
  return new Uint8Array(await response.arrayBuffer());
}
