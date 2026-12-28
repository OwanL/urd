import type { RefObject } from "preact";
import { useLayoutEffect, useRef } from "preact/hooks";
import { prefersReducedMotion } from "../../preferences/MotionPreference.ts";

const nativeSizing = CSS.supports("field-sizing", "content");
const sizeMotion = new WeakMap<HTMLTextAreaElement, Animation>();

function cancelMotion(field: HTMLTextAreaElement) {
  sizeMotion.get(field)?.cancel();
  sizeMotion.delete(field);
}

// Can start with the spare height left by a composer that was replaced at reveal.
export function settleComposerHeight(field: HTMLTextAreaElement, remaining: number) {
  if (remaining < 1 || prefersReducedMotion()) return;
  cancelMotion(field);
  const animation = field.animate([{ marginBottom: `${remaining}px` }, { marginBottom: "0px" }], {
    duration: Math.min(205, 120 + remaining * 0.85),
    easing: "cubic-bezier(.3,.03,.26,1)",
  });
  // Sample the starting offset in this commit, even if play is still pending.
  animation.currentTime = 0;
  sizeMotion.set(field, animation);
}

function fitText(field: HTMLTextAreaElement) {
  field.style.height = "0px";
  field.style.height = `${field.scrollHeight}px`;
}

// Rewrapping can move the last line even when the field stays at its height cap.
// Compare with the old scroll range so reading earlier lines doesn't snap to the end.
function keepEndCaretVisible(field: HTMLTextAreaElement, previousEnd: number) {
  if (document.activeElement !== field || field.selectionStart !== field.value.length) return;
  const below = previousEnd - field.scrollTop;
  if (below < parseFloat(getComputedStyle(field).lineHeight) / 2)
    field.scrollTop = field.scrollHeight;
}

export function useComposerSizing(input: RefObject<HTMLTextAreaElement | null>, text: string) {
  const updateSize = useRef<(() => void) | null>(null);
  useLayoutEffect(() => {
    const field = input.current;
    if (!field) return;
    if (!nativeSizing) fitText(field);
    let previous = field.getBoundingClientRect();
    let scrollEnd = field.scrollHeight - previous.height;
    // Remounting a draft puts the caret at the end but leaves the first line showing.
    if (scrollEnd > 0 && field.selectionStart === field.value.length) field.scrollTop = scrollEnd;
    let previousValue = field.value;
    let instantValue: string | null = null;

    const onInput = (event: InputEvent) => {
      const instant = event.isComposing || /composition|paste|drop|history/i.test(event.inputType);
      instantValue = instant ? field.value : null;
      if (instant) cancelMotion(field);
    };
    const measure = () => {
      if (!nativeSizing) fitText(field);
      const size = field.getBoundingClientRect();
      const last = previous;
      const changed = field.value !== previousValue;
      previous = size;
      previousValue = field.value;
      const lastEnd = scrollEnd;
      scrollEnd = field.scrollHeight - size.height;
      if (!changed && last.width && size.width && scrollEnd > lastEnd)
        keepEndCaretVisible(field, lastEnd);
      if (!size.width || size.width !== last.width) {
        cancelMotion(field);
        return;
      }
      const delta = size.height - last.height;
      if (Math.abs(delta) < 1) return;
      if (!changed || instantValue === field.value || prefersReducedMotion()) {
        cancelMotion(field);
        return;
      }
      const style = getComputedStyle(field);
      // Retarget from the visible edge if another edit interrupts the resize.
      const remaining = parseFloat(style.marginTop) + parseFloat(style.marginBottom) - delta;
      if (remaining >= 1) {
        // The draft is already at its final size. Release the spare space below it.
        settleComposerHeight(field, remaining);
        return;
      }
      cancelMotion(field);
      if (remaining > 0 || delta > parseFloat(style.lineHeight) + 1) return;
      // Leave the text and toolbar at their native positions. Only the top edge
      // catches up, within the padding above the first line (or attachment tray).
      const travel = field.previousElementSibling?.classList.contains("draft-image-previews")
        ? 4
        : 8;
      sizeMotion.set(
        field,
        field.animate([{ marginTop: `${Math.max(-travel, remaining)}px` }, { marginTop: "0px" }], {
          duration: 140,
          easing: "cubic-bezier(.22,.72,.25,1)",
        }),
      );
    };
    updateSize.current = measure;
    const observer = new ResizeObserver(([entry]) => {
      const size = entry?.borderBoxSize[0];
      if (size && (size.inlineSize !== previous.width || size.blockSize !== previous.height))
        measure();
    });
    field.addEventListener("input", onInput, true);
    observer.observe(field, { box: "border-box" });
    return () => {
      updateSize.current = null;
      field.removeEventListener("input", onInput, true);
      observer.disconnect();
      cancelMotion(field);
    };
  }, [input]);

  // Apply the offset in the same commit as the new value. Waiting for a resize
  // delivery can expose the final layout for a frame before the animation starts.
  useLayoutEffect(() => updateSize.current?.(), [input, text]);
}
