/** The client side of the Inspection Protocol; it imports nothing else from the engine. */

/**
 * Params and result of each Inspection Method, by name. Packages that register methods add theirs:
 * `declare module "@icicle-engine/core/protocol-client" { interface InspectionMethods { … } }`.
 */
export interface InspectionMethods {
  "rpc.discover": { params: Record<never, never>; result: OpenRpcDocument };
  "log.read": {
    params: {
      /** A cursor from an earlier read; 0 by default. */
      since?: number | undefined;
      /** The lowest level to return. */
      level?: LogLevel | undefined;
      source?: string | undefined;
      limit?: number | undefined;
    };
    /** `cursor` is where the next read continues. */
    result: { records: LogRecord[]; cursor: number };
  };
  "perf.read": {
    /** Counters to read; all by default. */
    params: { names?: string[] | undefined };
    result: {
      frame: number;
      /** Deterministic, so they can be asserted on. */
      counters: Record<string, number>;
      /** Milliseconds of the last Step by category, such as `schedules` and `systems`; empty without a Host clock. */
      timings: Record<string, Record<string, number>>;
    };
  };
}

export type LogLevel = "debug" | "info" | "warn" | "error";

/** One log record; it has no wall time, so the same inputs give the same log. */
export interface LogRecord {
  /** Steps run before it was written. */
  readonly frame: number;
  readonly level: LogLevel;
  /** A System's registered name, a Plugin's Namespace, or `host`. */
  readonly source: string;
  readonly msg: string;
  readonly data?: unknown;
}

/** What `rpc.discover` returns: an OpenRPC 1.3 document with methods sorted by name. */
export interface OpenRpcDocument {
  readonly openrpc: string;
  readonly info: { readonly title: string; readonly version: string };
  readonly methods: readonly {
    readonly name: string;
    readonly summary: string;
    readonly paramStructure: "by-name";
    readonly params: readonly {
      readonly name: string;
      readonly required: boolean;
      readonly schema: object;
    }[];
    readonly result: { readonly name: string; readonly schema: object };
    readonly "x-icicle-effect": "read" | "write" | "control";
    /** The Plugin that added the method. */
    readonly "x-icicle-plugin": string;
  }[];
}

type Params<M> = M extends keyof InspectionMethods
  ? InspectionMethods[M] extends { params: infer P }
    ? P
    : never
  : unknown;
type Result<M> = M extends keyof InspectionMethods
  ? InspectionMethods[M] extends { result: infer R }
    ? R
    : never
  : unknown;

/** Sends one JSON-RPC message and resolves to the response, or to nothing for notifications. */
export type Send = (message: string) => Promise<string | undefined>;

export interface InspectionClient {
  /** Calls one Inspection Method; rejects with an IcicleError when the App answers with an error. */
  call<M extends string>(method: M, params?: Params<M>): Promise<Result<M>>;
}

export function createInspectionClient(send: Send): InspectionClient {
  let next = 0;
  return {
    async call(method, params) {
      const id = ++next;
      const response = await send(JSON.stringify({ jsonrpc: "2.0", id, method, params }));
      const { result, error } = JSON.parse(response as string);
      if (error)
        throw new IcicleError(error.data?.kind, error.message, { ...error.data, code: error.code });
      return result;
    },
  };
}

/** The JSON-RPC error code of each engine error kind; any other kind gets -32010. */
const codes: Readonly<Record<string, number>> = {
  "icicle.parse_error": -32700,
  "icicle.invalid_request": -32600,
  "icicle.method_not_found": -32601,
  "icicle.invalid_params": -32602,
  "icicle.busy": -32000,
  "icicle.unknown_name": -32001,
  "icicle.no_entity": -32002,
  "icicle.forbidden": -32003,
  "icicle.bad_state": -32004,
  "icicle.gpu": -32005,
  "icicle.conflict": -32006,
  "icicle.method_failed": -32010,
};

export interface IcicleErrorDetails {
  /** JSON-RPC error code; by default the one of the error's kind. */
  readonly code?: number;
  readonly hint?: string;
  /** Where in the params the problem is, like `items[0].name`. */
  readonly path?: string;
  /** Close matches for a name that was not found. */
  readonly candidates?: readonly string[];
  readonly details?: unknown;
}

/** An error with a stable `kind` to branch on; it travels as a JSON-RPC error with the same fields. */
export class IcicleError extends Error {
  readonly code: number;
  readonly kind: string;
  readonly hint?: string;
  readonly path?: string;
  readonly candidates?: readonly string[];
  readonly details?: unknown;
  constructor(kind: string, message: string, data: IcicleErrorDetails = {}) {
    super(message);
    this.name = "IcicleError";
    this.kind = kind;
    this.code = data.code ?? codes[kind] ?? -32010;
    if (data.hint !== undefined) this.hint = data.hint;
    if (data.path !== undefined) this.path = data.path;
    if (data.candidates !== undefined) this.candidates = data.candidates;
    if (data.details !== undefined) this.details = data.details;
  }
}
