/**
 * A pointer-down handler that drags `value` sideways by `step` a pixel, once the pointer has
 * moved a few pixels (a plain click still focuses the input). Every write of one drag passes the
 * same gesture. Chromium delivers pointermove aligned to frames, so that is one write a frame.
 */
export function dragNumber(
  value: number,
  step: number,
  write: (value: number, gesture: object) => void,
): (down: PointerEvent) => void {
  return (down) => {
    const gesture = {};
    let dragging = false;
    const move = (event: PointerEvent) => {
      const dx = event.clientX - down.clientX;
      if (!dragging && Math.abs(dx) < 3) return;
      dragging = true;
      // Rounded to the step, so a float field does not collect 0.30000000000000004s.
      write(Number((value + dx * step).toFixed(step < 1 ? 2 : 0)), gesture);
    };
    const up = () => {
      removeEventListener("pointermove", move);
      removeEventListener("pointerup", up);
    };
    // On the window: the input is redrawn with each new value while the drag goes on.
    addEventListener("pointermove", move);
    addEventListener("pointerup", up);
  };
}
