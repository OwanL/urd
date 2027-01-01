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
    isComposing(event: KeyboardEvent) {
      return composing.current || event.isComposing || event.keyCode === 229;
    },
  };
}
