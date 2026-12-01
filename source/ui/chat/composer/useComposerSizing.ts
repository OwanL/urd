import type { RefObject } from "preact";
import { useLayoutEffect } from "preact/hooks";
import { prefersReducedMotion } from "../../preferences/MotionPreference.ts";

const nativeSizing = CSS.supports("field-sizing", "content");

function fitText(field: HTMLTextAreaElement) {
  field.style.height = "0px";
  field.style.height = `${field.scrollHeight}px`;
}

export function useComposerSizing(input: RefObject<HTMLTextAreaElement | null>, text: string) {
  useLayoutEffect(() => {
    if (!nativeSizing && input.current) fitText(input.current);
  }, [input, text]);

  useLayoutEffect(() => {
    const field = input.current;
    if (!field) return;
    let previous: ResizeObserverSize | undefined;
    let previousValue = field.value;
    let instantValue: string | null = null;
    let motion: Animation | undefined;

    const onInput = (event: InputEvent) => {
      const instant = event.isComposing || /composition|paste|drop|history/i.test(event.inputType);
      instantValue = instant ? field.value : null;
      if (instant) motion?.cancel();
    };
    const observer = new ResizeObserver(([entry]) => {
      const size = entry!.borderBoxSize[0]!;
      const last = previous;
      const changed = field.value !== previousValue;
      previous = size;
      previousValue = field.value;
      if (!last || size.inlineSize !== last.inlineSize) {
        motion?.cancel();
        if (!nativeSizing && size.inlineSize) fitText(field);
        return;
      }
      if (!size.inlineSize || !changed || instantValue === field.value || prefersReducedMotion()) {
        motion?.cancel();
        return;
      }
      const delta = size.blockSize - last.blockSize;
      if (Math.abs(delta) < 1) return;
      const style = getComputedStyle(field);
      // Retarget from the visible edge if another edit interrupts the resize.
      const remaining = parseFloat(style.marginTop) + parseFloat(style.marginBottom) - delta;
      motion?.cancel();
      if (remaining > 0) {
        // The draft is already at its final size. Release the spare space below it.
        motion = field.animate([{ marginBottom: `${remaining}px` }, { marginBottom: "0px" }], {
          duration: Math.min(205, 120 + remaining * 0.85),
          easing: "cubic-bezier(.3,.03,.26,1)",
        });
      } else if (delta <= parseFloat(style.lineHeight) + 1) {
        // Leave the text and toolbar at their native positions. Only the top edge
        // catches up, within the padding above the first line (or attachment tray).
        const travel = field.previousElementSibling?.classList.contains("draft-image-previews")
          ? 4
          : 12;
        motion = field.animate(
          [{ marginTop: `${Math.max(-travel, remaining)}px` }, { marginTop: "0px" }],
          {
            duration: 140,
            easing: "cubic-bezier(.22,.72,.25,1)",
          },
        );
      }
    });
    field.addEventListener("input", onInput);
    observer.observe(field, { box: "border-box" });
    return () => {
      field.removeEventListener("input", onInput);
      observer.disconnect();
      motion?.cancel();
    };
  }, [input]);
}
