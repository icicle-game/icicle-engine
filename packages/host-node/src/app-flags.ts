import { resolve } from "node:path";
import { pathToFileURL } from "node:url";
import { IcicleError, type JsonObject, type Optional } from "@icicle-engine/core";
import type { AppInputs } from "./headless.ts";

const invalidInput = (message: string): IcicleError =>
  new IcicleError("icicle.invalid_input", message);

function wholeNumber(flag: string, text: Optional<string>): Optional<number> {
  if (text === undefined) return undefined;
  if (!/^\d+$/.test(text)) throw invalidInput(`--${flag} must be a whole number, not "${text}".`);
  return Number(text);
}

function oneOf<T extends string>(
  flag: string,
  text: Optional<string>,
  choices: readonly T[],
): Optional<T> {
  if (text === undefined || choices.includes(text as T)) return text as Optional<T>;
  throw invalidInput(`--${flag} must be one of ${choices.join(", ")}, not "${text}".`);
}

/** Each `--config <plugin>=<json object>` by Plugin name. */
function parseConfigs(texts: Optional<readonly string[]>): Optional<Record<string, JsonObject>> {
  if (!texts) return undefined;
  return Object.fromEntries(
    texts.map((text) => {
      const at = text.indexOf("=");
      let config: unknown;
      try {
        config = at > 0 && JSON.parse(text.slice(at + 1));
      } catch {}
      if (typeof config !== "object" || config === null || Array.isArray(config))
        throw invalidInput(`--config takes <plugin>=<JSON object>, not "${text}".`);
      return [text.slice(0, at), config as JsonObject];
    }),
  );
}

/**
 * `--executor` and `--threads`; more than one thread asks for the Parallel Executor unless
 * `--executor` says otherwise. `<module>#<export>` names a third-party ExecutorFactory, the module
 * by its path from the working directory.
 */
function parseExecutor(values: {
  readonly executor?: Optional<string>;
  readonly threads?: Optional<string>;
}): { readonly executor: Optional<AppInputs["executor"]>; readonly workers: Optional<number> } {
  const workers = wholeNumber("threads", values.threads);
  if (workers === 0) throw invalidInput("--threads must be at least 1.");
  const given = values.executor;
  const [, path, name] = /^(.+)#([^#]+)$/.exec(given ?? "") ?? [];
  const builtIn = given === "auto" || given === "single" || given === "parallel";
  if (given !== undefined && !builtIn && !(path && name))
    throw invalidInput(
      `--executor must be auto, single, parallel or <module>#<export>, not "${given}".`,
    );
  const executor: AppInputs["executor"] =
    path && name
      ? { module: pathToFileURL(resolve(path)).href, export: name }
      : (given as Optional<"auto" | "single" | "parallel">);
  return {
    executor: executor ?? (workers !== undefined && workers > 1 ? "parallel" : undefined),
    workers,
  };
}

/** Flags shared by every command that builds an App (even without starting it). */
export const appFlags = {
  mode: { type: "string" },
  without: { type: "string", multiple: true },
  config: { type: "string", multiple: true },
} as const;

/** Flags shared by every command that starts an App (`icicle run`, `icicle serve`, `icicle-mcp`). */
export const serveAppFlags = {
  mode: { type: "string" },
  without: { type: "string", multiple: true },
  config: { type: "string", multiple: true },
  scene: { type: "string" },
  assets: { type: "string" },
  seed: { type: "string" },
  executor: { type: "string" },
  threads: { type: "string" },
} as const;

export interface AppFlagValues {
  readonly mode?: Optional<string>;
  readonly without?: Optional<readonly string[]>;
  readonly config?: Optional<readonly string[]>;
  readonly scene?: Optional<string>;
  readonly assets?: Optional<string>;
  readonly seed?: Optional<string>;
  readonly executor?: Optional<string>;
  readonly threads?: Optional<string>;
}

/** Parses `appFlags` / `serveAppFlags` values and `game` into `AppInputs`; throws `icicle.invalid_input` on a bad flag. */
export function parseAppInputs(values: AppFlagValues, game: string): AppInputs {
  const mode = oneOf("mode", values.mode, ["edit", "play"]);
  const configure = parseConfigs(values.config);
  const seed = wholeNumber("seed", values.seed);
  const { executor, workers } = parseExecutor(values);
  return {
    game,
    ...(mode !== undefined && { mode }),
    ...(values.without !== undefined && { without: values.without }),
    ...(configure !== undefined && { configure }),
    ...(values.scene !== undefined && { scene: values.scene }),
    ...(values.assets !== undefined && { assets: values.assets }),
    ...(seed !== undefined && { seed }),
    ...(executor !== undefined && { executor }),
    ...(workers !== undefined && { workers }),
  };
}
