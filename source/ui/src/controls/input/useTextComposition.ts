import { useRef } from "preact/hooks";

// Some IMEs omit the key event flag or end composition before the final keydown.
export function useTextComposition() {
  const composing = useRef(false);
  return {
    onCompositionStart() {
      composing.current = true;
    },
    onCompositionEnd() {
      composing.current = false;
    },
    isComposing(event: KeyboardEvent | InputEvent) {
      return (
        composing.current || event.isComposing || ("keyCode" in event && event.keyCode === 229)
      );
    },
  };
}
