import type { Connect } from "./app-sessions.ts";

/** One call the Editor made, as an agent would make it again through the Relay. */
export interface LoggedCall {
  /** The App it went to; none for a client of the Host alone. */
  readonly appId?: string;
  readonly method: string;
  readonly params?: unknown;
  /** Whether it was answered with an error, or not at all. */
  failed?: true;
  /** The kind of the error it was answered with, if the error has one. */
  error?: string;
}

/** `connect`, with each call made through any of its clients pushed onto `calls` as it is sent. */
export function logCalls(connect: Connect, calls: LoggedCall[]): Connect {
  return (appId, options) => {
    const send = connect(appId, options);
    return async (message) => {
      const { method, params } = JSON.parse(message);
      const call: LoggedCall = {
        ...(appId !== undefined && { appId }),
        method,
        ...(params !== undefined && { params }),
      };
      calls.push(call);
      try {
        const answer = await send(message);
        const { error } = answer === undefined ? {} : JSON.parse(answer);
        if (error) call.failed = true;
        if (typeof error?.data?.kind === "string") call.error = error.data.kind;
        return answer;
      } catch (e) {
        call.failed = true;
        throw e;
      }
    };
  };
}
