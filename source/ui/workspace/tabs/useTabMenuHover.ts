import { useCallback, useLayoutEffect, useRef } from "preact/hooks";

// A brief dwell avoids opening menus while crossing the strip. The exit delay bridges the gap
// between a trigger and its popover in the top layer.
export function useTabMenuHover() {
  const timer = useRef<ReturnType<typeof setTimeout> | undefined>(undefined);
  const cancel = useCallback(() => clearTimeout(timer.current), []);
  useLayoutEffect(() => cancel, [cancel]);

  return {
    cancel,
    enter(event: PointerEvent, reveal?: () => void) {
      if (event.pointerType === "touch" || event.buttons || document.hidden) return;
      cancel();
      if (reveal) timer.current = setTimeout(reveal, 150);
    },
    leave(dismiss?: () => void) {
      cancel();
      if (dismiss) timer.current = setTimeout(dismiss, 250);
    },
  };
}
