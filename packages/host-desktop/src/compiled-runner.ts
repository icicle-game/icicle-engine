import type { AnyPlugin, Optional } from "@icicle-engine/core";
import {
  type AppInputs,
  flagsUsage,
  formatCliError,
  openBundledProject,
} from "@icicle-engine/host-node";
import {
  type DesktopSessionIo,
  desktopFlags,
  parseDesktopFlags,
  runDesktopSession,
  type WindowLaunch,
} from "./desktop-flags.ts";

/** Output streams used by a compiled standalone desktop executable. */
export type CompiledDesktopIo = DesktopSessionIo;

/** The native window options parsed from a compiled desktop executable's command line. */
export type CompiledWindowLaunch = WindowLaunch;

/** Parsed command-line options for a compiled standalone desktop executable. */
export interface CompiledDesktopLaunch {
  readonly app: Omit<AppInputs, "game">;
  readonly window: CompiledWindowLaunch;
  readonly http: Optional<{ readonly port: number }>;
  readonly readOnly: Optional<boolean>;
}

/** Parses CLI flags for a compiled standalone desktop executable (no positional Project argument). */
export function parseCompiledDesktopArgs(args: readonly string[]): CompiledDesktopLaunch {
  const { app, window, http, readOnly } = parseDesktopFlags(args, {
    positional: "none",
    defaultGpu: "hardware",
  });
  return { app, window, http, readOnly };
}

/**
 * Boots a compiled desktop Game against its sibling `project/` directory, runs the native desktop
 * loop until the window closes or a signal arrives, and returns the process exit code.
 */
export async function runCompiledDesktop(
  game: AnyPlugin,
  projectDir: string,
  args: readonly string[],
  io: CompiledDesktopIo = process,
): Promise<number> {
  if (args.includes("--help") || args.includes("-h")) {
    io.stdout.write(`Usage: <app> [flags]\n${flagsUsage(desktopFlags)}\n`);
    return 0;
  }
  try {
    const { app: flagInputs, window, http, readOnly } = parseCompiledDesktopArgs(args);
    const app = await openBundledProject(projectDir, game, flagInputs);
    return await runDesktopSession({ app, ...window, http, readOnly }, io);
  } catch (e) {
    const { exitCode, json } = formatCliError(e);
    io.stdout.write(json);
    return exitCode;
  }
}
