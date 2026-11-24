/**
 * A pointer-down handler that drags `value` sideways by `step` a pixel, once the pointer has
 * moved a few pixels: Shift drags ten times finer, Ctrl or Cmd snaps to whole steps, as an integer
 * always does, and Esc puts back the value the drag began from. Every write of one drag passes the
 * same gesture. A pointer let go before it moved is a `click`. Chromium delivers pointermove
 * aligned to frames, so that is one write a frame.
 */
export function dragNumber(
  value: number,
  step: number,
  write: (value: number, gesture: object) => void,
  { integer = false, click }: { integer?: boolean; click?: () => void } = {},
): (down: PointerEvent) => void {
  return (down) => {
    const gesture = {};
    const body = (down.target as Element).ownerDocument.body;
    let dragging = false;
    const move = (event: PointerEvent) => {
      const dx = event.clientX - down.clientX;
      if (!dragging && Math.abs(dx) < 3) return;
      dragging = true;
      body.dataset.dragging = "number";
      const moved = value + dx * step * (event.shiftKey ? 0.1 : 1);
      const snapped =
        integer || event.ctrlKey || event.metaKey ? Math.round(moved / step) * step : moved;
      // Rounded, so a float field does not collect 0.30000000000000004s.
      write(Number(snapped.toFixed(integer ? 0 : 3)), gesture);
    };
    const key = (event: KeyboardEvent) => {
      if (event.key !== "Escape" || !dragging) return;
      write(value, gesture);
      end();
    };
    const up = () => {
      if (!dragging) click?.();
      end();
    };
    const end = () => {
      delete body.dataset.dragging;
      removeEventListener("pointermove", move);
      removeEventListener("pointerup", up);
      removeEventListener("keydown", key);
    };
    // On the window: the input is redrawn with each new value while the drag goes on.
    addEventListener("pointermove", move);
    addEventListener("pointerup", up);
    addEventListener("keydown", key);
  };
}
