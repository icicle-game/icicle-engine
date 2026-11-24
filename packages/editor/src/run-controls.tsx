import type { JSX } from "@solidjs/web";
import type { AppSessions } from "./app-sessions.ts";
import { m } from "./i18n/i18n.ts";

/** Run, Pause, Resume, Step and Stop: Host Methods and the Play App's Driver methods. */
export function RunControls(props: {
  apps: AppSessions;
  report: (error: Error) => void;
}): JSX.Element {
  const { apps, report } = props;
  const play = () => apps.apps().find((a) => a.appId === "play");
  const act = (action: () => Promise<void>) => () => action().catch(report);
  return (
    <>
      <button type="button" disabled={play() !== undefined} onClick={act(apps.play)}>
        {m().shell.run}
      </button>
      <button
        type="button"
        disabled={play()?.status !== "running"}
        onClick={act(() => apps.control("app.pause"))}
      >
        {m().shell.pause}
      </button>
      <button
        type="button"
        disabled={play()?.status !== "paused"}
        onClick={act(() => apps.control("app.resume"))}
      >
        {m().shell.resume}
      </button>
      <button
        type="button"
        disabled={play()?.status !== "paused"}
        onClick={act(() => apps.control("app.step"))}
      >
        {m().shell.step}
      </button>
      <button type="button" disabled={play() === undefined} onClick={act(apps.stop)}>
        {m().shell.stop}
      </button>
    </>
  );
}
