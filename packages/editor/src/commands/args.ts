import { type Optional, type Schema, schema } from "@icicle-engine/core";

/** An id in `args`, such as a Theme id, valid when `why` answers nothing for it. */
export const checkedId = (why: (id: string) => Optional<string>): Schema<string> =>
  schema.raw<string>({ type: "string" }, (value, path) => {
    const problem = typeof value === "string" ? why(value) : "must be a string";
    return problem === undefined ? undefined : { path, message: problem };
  });
