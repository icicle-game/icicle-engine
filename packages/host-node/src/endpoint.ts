import { IcicleError, type Optional, type Send } from "@icicle-engine/core";
import { endpointUrl } from "@icicle-engine/node-io";

const disconnectHint =
  "Check that the dev server, the Editor or icicle serve --http still serves the App at this url.";

const lost = (url: string, error: Error): IcicleError =>
  new IcicleError(
    "icicle.disconnected",
    `Lost the App at ${url}: ${(error.cause as Optional<Error>)?.message ?? error.message}`,
    { hint: disconnectHint },
  );

export interface ConnectHttpOptions {
  /** Project directory used to resolve `auto` / `auto/<appId>` via its Endpoint File; defaults to `process.cwd()`. */
  readonly project?: Optional<string>;
  /**
   * When true, a Relay url without an appId pins to the latest App listed at `/__icicle/apps` on
   * the first call, and every call checks that App's Instance Id in the same batch — failing with
   * `icicle.disconnected` once that App disappears or is rebuilt.
   */
  readonly pin?: Optional<boolean>;
}

/** Sends one JSON-RPC message to `targetUrl` over HTTP POST, passing Relay JSON-RPC errors through. */
async function postRpc(
  targetUrl: string,
  message: string,
  signal?: AbortSignal,
): Promise<Optional<string>> {
  const response = await fetch(targetUrl, {
    method: "POST",
    body: message,
    signal: signal ?? null,
  }).catch((e: Error) => {
    throw lost(targetUrl, e);
  });
  const text = await response.text().catch((e: Error) => {
    throw lost(targetUrl, e);
  });
  if (response.status === 204 && text === "") return undefined;
  // The Relay answers its own errors (e.g. 404 unknown_name, 502 disconnected, 504 timeout) as
  // JSON-RPC with a non-2xx status; pass any JSON-RPC body straight to the Inspection Client.
  try {
    const parsed: unknown = JSON.parse(text);
    if (
      Array.isArray(parsed) ||
      (typeof parsed === "object" && parsed !== null && "jsonrpc" in parsed)
    ) {
      return text;
    }
  } catch {}
  const answer = `${response.status} ${text.slice(0, 200)}`;
  throw new IcicleError("icicle.disconnected", `No App answers at ${targetUrl}: ${answer}`, {
    hint: disconnectHint,
  });
}

/**
 * Connects to an Inspection Protocol HTTP endpoint (`http://.../__icicle/rpc[/<appId>]`, `auto`,
 * or `auto/<appId>`). Resolves `auto` via the Project's Endpoint File at every call (unless pinned),
 * passes Relay non-2xx JSON-RPC errors through intact, and turns unreachable or non-App responses
 * into `icicle.disconnected`.
 */
export function connectHttp(url: string, options: ConnectHttpOptions = {}): Send {
  const root = options.project ?? process.cwd();
  const resolveUrl = () => endpointUrl(url, root);
  if (!options.pin) {
    return async (message, signal) => postRpc(await resolveUrl(), message, signal);
  }

  let pinPromise: Optional<Promise<{ readonly url: string; readonly appId?: Optional<string> }>>;
  let pinnedInstance: Optional<string>;

  const discoverPin = async (signal?: AbortSignal) => {
    const resolved = await resolveUrl();
    if (!resolved.endsWith("/__icicle/rpc")) return { url: resolved };
    const listing = resolved.replace(/rpc$/, "apps");
    const response = await fetch(listing, { signal: signal ?? null }).catch((e: Error) => {
      throw lost(listing, e);
    });
    const apps = (await response.json().catch((e: Error) => {
      throw lost(listing, e);
    })) as unknown;
    type Entry = { readonly appId?: Optional<string>; readonly role?: Optional<string> };
    const list = Array.isArray(apps) ? (apps as readonly Entry[]) : [];
    const games = list.filter((a) => a.role !== "editor");
    const appId = (games.length > 0 ? games : list).at(-1)?.appId;
    if (appId === undefined) {
      throw new IcicleError("icicle.disconnected", `No App is open at ${resolved}.`, {
        hint: disconnectHint,
      });
    }
    return { url: `${resolved}/${appId}`, appId };
  };

  return async (message, signal) => {
    pinPromise ??= discoverPin(signal).catch((e) => {
      pinPromise = undefined;
      throw e;
    });
    const { url: targetUrl, appId } = await pinPromise;
    if (appId === undefined) return postRpc(targetUrl, message, signal);

    // Put app.info after the message in one batch: a build never comes back, so if app.info
    // reached the pinned build then the message did too, even when requests run sequentially.
    const check = JSON.stringify({ jsonrpc: "2.0", id: "icicle.pin", method: "app.info" });
    const raw = await postRpc(targetUrl, `[${message},${check}]`, signal);
    const response: unknown = JSON.parse(raw as string);
    if (!Array.isArray(response)) {
      const error = (
        response as Optional<{
          readonly error?: {
            readonly message?: string;
            readonly data?: { readonly kind?: string };
          };
        }>
      )?.error;
      if (error?.data?.kind === "icicle.unknown_name") {
        throw new IcicleError(
          "icicle.disconnected",
          `The App "${appId}" this client is pinned to is gone: ${error.message ?? ""}`,
          { hint: "Reconnect to follow the latest App, or name one in the url." },
        );
      }
      return JSON.stringify(response);
    }
    type Answer = {
      readonly id?: unknown;
      readonly result?: { readonly instance?: Optional<string> };
    };
    const info = (response as readonly Answer[]).find((r) => r.id === "icicle.pin");
    pinnedInstance ??= info?.result?.instance;
    if (info?.result?.instance !== pinnedInstance) {
      throw new IcicleError(
        "icicle.disconnected",
        `The App "${appId}" this client is pinned to was rebuilt or opened again.`,
        { hint: "Reconnect to follow the latest App, or name one in the url." },
      );
    }
    return JSON.stringify((response as readonly Answer[]).find((r) => r.id !== "icicle.pin"));
  };
}
