import type { RefObject } from "preact";
import { useCallback, useLayoutEffect, useRef } from "preact/hooks";
import { prefersReducedMotion } from "../../preferences/MotionPreference.ts";

interface TabPosition {
  element: HTMLElement;
  left: number;
}

const workingMotion = { duration: 160, easing: "cubic-bezier(0.2, 0.7, 0.3, 1)" };

function visibleBounds(strip: HTMLElement | null, tab: HTMLElement | undefined) {
  if (!strip || !tab?.isConnected) return null;
  const bounds = tab.getBoundingClientRect();
  const viewport = strip.getBoundingClientRect();
  return bounds.width && bounds.left >= viewport.left && bounds.right <= viewport.right
    ? bounds
    : null;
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
  const previews = useRef(new Map<string, HTMLElement>());
  const committed = previous.current;
  const moving = !dragging && !prefersReducedMotion();
  // Read from the committed DOM before Preact moves a tab between the two containers.
  const dockFrom =
    moving && attached && committed?.attached !== attached
      ? visibleBounds(strip.current, committed?.positions.get(attached)?.element)?.left
      : undefined;
  const returnFrom =
    moving && committed?.attached && committed.attached !== attached
      ? slot.current?.querySelector(".chat-tab")?.getBoundingClientRect().left
      : undefined;
  const leaving =
    moving && committed && committed.working !== working
      ? working.split(",").flatMap((id) => {
          const tab = committed.positions.get(id)?.element;
          const bounds = visibleBounds(strip.current, tab);
          const title = tab?.querySelector(".tab-title")?.textContent;
          return bounds && title ? [{ id, bounds, title }] : [];
        })
      : null;

  const cancelMotion = useCallback(() => {
    for (const animation of animations.current.values()) animation.cancel();
    animations.current.clear();
    for (const preview of previews.current.values()) preview.remove();
    previews.current.clear();
    slot.current?.classList.remove("is-docking");
  }, [slot]);

  useLayoutEffect(() => {
    const observer = new MutationObserver(() => {
      if (prefersReducedMotion()) cancelMotion();
    });
    observer.observe(document.documentElement, { attributeFilter: ["data-reduced-motion"] });
    return () => {
      observer.disconnect();
      cancelMotion();
    };
  }, [cancelMotion]);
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
    for (const [id, preview] of previews.current) {
      if (id === attached || positions.has(id)) animations.current.get(preview)?.cancel();
    }
    if (!moving || !before || (before.working === working && before.attached === attached)) return;

    function animate(tab: HTMLElement, frames: Keyframe[], onEnd?: () => void) {
      animations.current.get(tab)?.cancel();
      const animation = tab.animate(frames, workingMotion);
      animations.current.set(tab, animation);
      animation.onfinish = animation.oncancel = () => {
        if (animations.current.get(tab) !== animation) return;
        animations.current.delete(tab);
        onEnd?.();
      };
    }

    function slide(tab: HTMLElement, offset: number, fade = false, onEnd?: () => void) {
      animate(
        tab,
        [
          { translate: `${offset}px`, ...(fade && { opacity: 0 }) },
          { translate: "0px", ...(fade && { opacity: 1 }) },
        ],
        onEnd,
      );
    }

    if (dockFrom !== undefined) {
      const tab = destination.querySelector<HTMLElement>(".chat-tab");
      const bounds = tab?.getBoundingClientRect();
      if (tab && bounds?.width && dockFrom !== bounds.left) {
        destination.classList.add("is-docking");
        slide(tab, dockFrom - bounds.left, false, () => destination.classList.remove("is-docking"));
      }
    }

    const overflowing = element.scrollWidth > element.clientWidth;
    const previousWorking = new Set(before.working.split(","));
    for (const [id, tab] of positions) {
      const old = before.positions.get(id);
      if (!old) {
        if (id === before.attached || previousWorking.has(id)) {
          const left = tab.element.getBoundingClientRect().left;
          // On a narrow, scrolling strip, fade in at the destination rather than sliding
          // underneath clipped tabs or expanding the scroll range.
          const offset =
            id === before.attached && returnFrom !== undefined ? returnFrom - left : -8;
          slide(tab.element, overflowing ? 0 : offset, true);
        }
      } else if (!overflowing && old.left !== tab.left) {
        // Use offsets inside the strip: the launcher and slot animate their own widths.
        const currentOffset = animations.current.has(tab.element)
          ? Number.parseFloat(getComputedStyle(tab.element).translate) || 0
          : 0;
        slide(tab.element, old.left + currentOffset - tab.left);
      }
    }

    for (const { id, bounds, title } of leaving ?? []) {
      const preview = document.createElement("div");
      preview.className = "working-tab-preview";
      preview.setAttribute("aria-hidden", "true");
      preview.textContent = title;
      Object.assign(preview.style, {
        left: `${bounds.left}px`,
        top: `${bounds.top}px`,
        width: `${bounds.width}px`,
        height: `${bounds.height}px`,
      });
      document.body.append(preview);
      previews.current.set(id, preview);
      // The regular tab is already gone, so menus and keyboard navigation see the new layout.
      animate(
        preview,
        [
          { translate: "0px", opacity: 1 },
          { translate: "-12px", opacity: 0 },
        ],
        () => {
          if (previews.current.get(id) === preview) previews.current.delete(id);
          preview.remove();
        },
      );
    }
  }, [strip, slot, layout, working, attached, moving, dockFrom, returnFrom, leaving]);

  return cancelMotion;
}
