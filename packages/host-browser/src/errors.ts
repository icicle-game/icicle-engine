/** The error's message, and the file, line and column it was thrown at when its stack tells. */
export function describe(e: unknown): string {
  if (!(e instanceof Error)) return String(e);
  const at = /(?:https?|blob|file):\/\/\S+?:\d+:\d+/.exec(e.stack ?? "")?.[0];
  return at === undefined || e.message.includes(at) ? e.message : `${e.message} (at ${at})`;
}

/** An error event's message, and the file, line and column it names. */
export function located(e: ErrorEvent, fallback: string): string {
  const at = e.filename ? ` (at ${e.filename}:${e.lineno}:${e.colno})` : "";
  return `${e.message || fallback}${at}`;
}
