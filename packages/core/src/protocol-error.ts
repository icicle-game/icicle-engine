/** Builds the Inspection Protocol errors that say which param is wrong, and why. */
import { IcicleError, type IcicleErrorDetails } from "./protocol-client.ts";
import { closest } from "./registry.ts";

type Details = Omit<IcicleErrorDetails, "code">;

/** The icicle.invalid_params of the param at `path`, "" for the params themselves: `why`, like `must be a number`. */
export const invalidParams = (path: string, why: string, extra: Details = {}): IcicleError =>
  new IcicleError(
    "icicle.invalid_params",
    `Invalid params: ${path ? `"${path}"` : "params"} ${why.replace(/\.$/, "")}.`,
    { path, ...extra },
  );

/** The icicle.conflict of the param at `path`: `why`, like `names a file that exists`. */
export const conflict = (path: string, why: string): IcicleError =>
  new IcicleError("icicle.conflict", `"${path}" ${why}.`, { path });

/** The icicle.unknown_name of the param at `path`: `name` is no `what`, like `Component`, of those `known`. */
export const unknownName = (
  what: string,
  name: string,
  known: Iterable<string>,
  path: string,
  extra: Details = {},
): IcicleError =>
  new IcicleError("icicle.unknown_name", `There is no ${what} "${name}".`, {
    path,
    candidates: closest(name, [...known]),
    ...extra,
  });

/** The icicle.method_not_found of `method`, which is none of those `known`. */
export const unknownMethod = (
  method: string,
  known: Iterable<string>,
  extra: Details = {},
): IcicleError =>
  new IcicleError("icicle.method_not_found", `Method "${method}" is not registered.`, {
    candidates: closest(method, [...known]),
    hint: "Call rpc.discover to list every method.",
    ...extra,
  });
