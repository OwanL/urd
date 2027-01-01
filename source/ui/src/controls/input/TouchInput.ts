// Trust the actual pointer on hybrids. Keyboard-activated buttons have no click count.
// For a plain MouseEvent or a form submission, fall back to the primary pointer.
export function usesTouchInput(event?: MouseEvent) {
  if (event instanceof PointerEvent && event.pointerType)
    return event.pointerType === "touch" || event.pointerType === "pen";
  return event?.detail !== 0 && window.matchMedia("(pointer: coarse)").matches;
}

// A layout handoff isn't a request to open the software keyboard.
export function restoreTextFocus(input: HTMLTextAreaElement | null) {
  if (!usesTouchInput()) input?.focus({ preventScroll: true });
}
