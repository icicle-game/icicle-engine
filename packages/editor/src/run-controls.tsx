import type { JSX } from "@solidjs/web";
import type { AppSessions } from "./app-sessions.ts";
import { m } from "./i18n/i18n.ts";
import { Pause, Play, Square, StepForward } from "./theme/icons.ts";
import { IconButton } from "./ui/button.tsx";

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
      <IconButton label={m().shell.run} disabled={play() !== undefined} onClick={act(apps.play)}>
        <Play />
      </IconButton>
      <IconButton
        label={m().shell.pause}
        disabled={play()?.status !== "running"}
        onClick={act(() => apps.control("app.pause"))}
      >
        <Pause />
      </IconButton>
      <IconButton
        label={m().shell.resume}
        disabled={play()?.status !== "paused"}
        onClick={act(() => apps.control("app.resume"))}
      >
        <Play />
      </IconButton>
      <IconButton
        label={m().shell.step}
        disabled={play()?.status !== "paused"}
        onClick={act(() => apps.control("app.step"))}
      >
        <StepForward />
      </IconButton>
      <IconButton label={m().shell.stop} disabled={play() === undefined} onClick={act(apps.stop)}>
        <Square />
      </IconButton>
    </>
  );
}
