import type { HostInput, HostInputEvent, Optional } from "@icicle-engine/core";
import type { WorkerMessageScope } from "./files.ts";
import type { ClipboardReply, PageToWorker, WorkerToPage } from "./worker-protocol.ts";

/** How long a paste waits for the App to ask for the clipboard, in milliseconds. */
const PASTE_WAIT = 1000;

/**
 * The App Worker's Host Input, whose other end is the page's `attachCanvasInput` and
 * `serveClipboard`.
 */
export function workerInput(scope: WorkerMessageScope): HostInput {
  const pending: HostInputEvent[] = [];
  let pasted: Optional<{ readonly text: string; readonly at: number }>;
  scope.addEventListener("message", ({ data }: MessageEvent<PageToWorker>) => {
    if (data?.kind === "input-events") pending.push(...data.events);
    else if (data?.kind === "pasted") pasted = { text: data.text, at: performance.now() };
  });
  const post = (message: WorkerToPage) => scope.postMessage(message);
  const clipboard = (write?: string) =>
    new Promise<string>((resolve, reject) => {
      const { port1, port2 } = new MessageChannel();
      port1.onmessage = ({ data }: MessageEvent<ClipboardReply>) => {
        port1.close();
        if (data.error === undefined) resolve(data.text ?? "");
        else reject(new Error(data.error));
      };
      const message: WorkerToPage = { kind: "clipboard", write };
      scope.postMessage(message, [port2]);
    });
  return {
    drain: () => pending.splice(0),
    setImeState: (window, state) => post({ kind: "ime-state", window, state }),
    setCursor: (window, cursor) => post({ kind: "cursor", window, cursor }),
    setPointerLock: (window, locked) => post({ kind: "pointer-lock", window, locked }),
    async readClipboard() {
      const paste = pasted;
      pasted = undefined;
      return paste && performance.now() - paste.at < PASTE_WAIT ? paste.text : clipboard();
    },
    async writeClipboard(text) {
      pasted = undefined;
      await clipboard(text);
    },
  };
}
