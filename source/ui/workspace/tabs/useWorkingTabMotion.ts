import type { RefObject } from "preact";
import { useCallback, useLayoutEffect, useRef } from "preact/hooks";

interface TabPosition {
  element: HTMLElement;
  left: number;
}

// The slot itself expands in CSS. Move regular tabs only by their offset inside the strip,
// so this also covers a working tab returning between two others without counting the slot twice.
export function useWorkingTabMotion(
  strip: RefObject<HTMLDivElement | null>,
  layout: string,
  working: string,
  attached: boolean,
  dragging: boolean,
) {
  const previous = useRef<{
    working: string;
    attached: boolean;
    positions: Map<string, TabPosition>;
  } | null>(null);
  const animations = useRef(new Map<HTMLElement, Animation>());

  const cancelMotion = useCallback(() => {
    for (const animation of animations.current.values()) animation.cancel();
    animations.current.clear();
  }, []);

  useLayoutEffect(() => cancelMotion, [cancelMotion]);
  useLayoutEffect(() => {
    const element = strip.current;
    if (!element) return;
    const positions = new Map(
      [...element.querySelectorAll<HTMLElement>(".chat-tab")].map((tab) => [
        tab.dataset.tabId!,
        { element: tab, left: tab.offsetLeft },
      ]),
    );
    const before = previous.current;
    previous.current = { working, attached, positions };
    if (dragging || !before || (before.working === working && before.attached === attached)) return;
    if (
      element.scrollWidth > element.clientWidth ||
      window.matchMedia("(prefers-reduced-motion: reduce)").matches
    )
      return;

    for (const [id, tab] of positions) {
      const old = before.positions.get(id);
      if (!old || old.left === tab.left) continue;
      const running = animations.current.get(tab.element);
      const currentOffset = running
        ? Number.parseFloat(getComputedStyle(tab.element).translate) || 0
        : 0;
      running?.cancel();
      const animation = tab.element.animate(
        [{ translate: `${old.left + currentOffset - tab.left}px` }, { translate: "0px" }],
        { duration: 160, easing: "cubic-bezier(0.2, 0.7, 0.3, 1)" },
      );
      animations.current.set(tab.element, animation);
      animation.onfinish = () => {
        if (animations.current.get(tab.element) === animation)
          animations.current.delete(tab.element);
      };
      animation.oncancel = animation.onfinish;
    }
  }, [strip, layout, working, attached, dragging]);

  return cancelMotion;
}
