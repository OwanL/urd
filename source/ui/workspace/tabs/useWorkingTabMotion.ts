import type { RefObject } from "preact";
import { useCallback, useLayoutEffect, useRef } from "preact/hooks";
import { prefersReducedMotion } from "../../preferences/MotionPreference.ts";

interface TabPosition {
  element: HTMLElement;
  left: number;
}

const workingMotion = { duration: 160, easing: "cubic-bezier(0.2, 0.7, 0.3, 1)" };

function visibleLeft(strip: HTMLElement | null, tab: HTMLElement | undefined): number | null {
  if (!strip || !tab?.isConnected) return null;
  const bounds = tab.getBoundingClientRect();
  const viewport = strip.getBoundingClientRect();
  return bounds.left >= viewport.left && bounds.right <= viewport.right ? bounds.left : null;
}

export function useWorkingTabMotion(
  strip: RefObject<HTMLDivElement | null>,
  slot: RefObject<HTMLDivElement | null>,
  layout: string,
  working: string,
  attached: string | null,
  dragging: boolean,
) {
  const previous = useRef<{
    working: string;
    attached: string | null;
    positions: Map<string, TabPosition>;
  } | null>(null);
  const animations = useRef(new Map<HTMLElement, Animation>());

  // The attached tab mounts in a new container. Read its position before the strip node is removed.
  const origin =
    attached && previous.current?.attached !== attached && !dragging && !prefersReducedMotion()
      ? visibleLeft(strip.current, previous.current?.positions.get(attached)?.element)
      : null;

  const cancelMotion = useCallback(() => {
    for (const animation of animations.current.values()) animation.cancel();
    animations.current.clear();
    slot.current?.classList.remove("is-docking");
  }, [slot]);

  useLayoutEffect(() => cancelMotion, [cancelMotion]);
  useLayoutEffect(() => {
    const element = strip.current;
    const destination = slot.current;
    if (!element || !destination) return;
    for (const [tab, animation] of animations.current) {
      if (tab.isConnected) continue;
      animations.current.delete(tab);
      animation.cancel();
    }
    const positions = new Map(
      [...element.querySelectorAll<HTMLElement>(".chat-tab")].map((tab) => [
        tab.dataset.tabId!,
        { element: tab, left: tab.offsetLeft },
      ]),
    );
    const before = previous.current;
    previous.current = { working, attached, positions };
    if (before?.attached !== attached) destination.classList.remove("is-docking");
    if (dragging || !before || prefersReducedMotion()) return;
    if (before.working === working && before.attached === attached) return;

    function slide(tab: HTMLElement, offset: number, onEnd?: () => void) {
      animations.current.get(tab)?.cancel();
      const animation = tab.animate(
        [{ translate: `${offset}px` }, { translate: "0px" }],
        workingMotion,
      );
      animations.current.set(tab, animation);
      animation.onfinish = animation.oncancel = () => {
        if (animations.current.get(tab) !== animation) return;
        animations.current.delete(tab);
        onEnd?.();
      };
    }

    if (origin !== null) {
      const tab = destination.querySelector<HTMLElement>(".chat-tab");
      const bounds = tab?.getBoundingClientRect();
      if (tab && bounds?.width && origin !== bounds.left) {
        destination.classList.add("is-docking");
        slide(tab, origin - bounds.left, () => destination.classList.remove("is-docking"));
      }
    }

    // The slot expands in CSS. Move regular tabs only by their offset inside the strip,
    // so a tab returning between two others doesn't count the slot's movement twice.
    if (element.scrollWidth > element.clientWidth) return;
    for (const [id, tab] of positions) {
      const old = before.positions.get(id);
      if (!old || old.left === tab.left) continue;
      const currentOffset = animations.current.has(tab.element)
        ? Number.parseFloat(getComputedStyle(tab.element).translate) || 0
        : 0;
      slide(tab.element, old.left + currentOffset - tab.left);
    }
  }, [strip, slot, layout, working, attached, dragging, origin]);

  return cancelMotion;
}
