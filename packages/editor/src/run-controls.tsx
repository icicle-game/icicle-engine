import type { JSX } from "preact";
import type { AppSessions } from "./app-sessions.ts";

/** Run, Pause, Resume, Step and Stop: Host Methods and the Play App's Driver methods. */
export function RunControls({
  apps,
  report,
}: {
  apps: AppSessions;
  report: (error: Error) => void;
}): JSX.Element {
  const play = apps.apps.value.find((a) => a.appId === "play");
  const act = (action: () => Promise<void>) => () => action().catch(report);
  return (
    <>
      <button type="button" disabled={play !== undefined} onClick={act(apps.play)}>
        Run
      </button>
      <button
        type="button"
        disabled={play?.status !== "running"}
        onClick={act(() => apps.control("app.pause"))}
      >
        Pause
      </button>
      <button
        type="button"
        disabled={play?.status !== "paused"}
        onClick={act(() => apps.control("app.resume"))}
      >
        Resume
      </button>
      <button
        type="button"
        disabled={play?.status !== "paused"}
        onClick={act(() => apps.control("app.step"))}
      >
        Step
      </button>
      <button type="button" disabled={play === undefined} onClick={act(apps.stop)}>
        Stop
      </button>
    </>
  );
}
