import { useLayoutEffect, useRef, useState } from "preact/hooks";
import { springEasing } from "../../controls/SpringEasing.ts";
import { prefersReducedMotion } from "../../preferences/MotionPreference.ts";
import { tabDragIndex, tabDragOffset, type TabGroup } from "./TabOrder.ts";

const dragSpring = springEasing(0.52);
const neighborTravel = 16;
const dropPaddingY = 8;

// Keep layout fixed during a gesture; transforms use a single content-space snapshot.
export function useTabDrag(
  order: readonly { id: string; group: TabGroup }[],
  onRelease: (id: string, drop: { beforeId: string | null } | null) => void,
  enabled: boolean,
) {
  const strip = useRef<HTMLDivElement>(null);
  const latest = useRef({ order, onRelease, enabled });
  latest.current = { order, onRelease, enabled };
  const stop = useRef<((unmount?: boolean) => void) | null>(null);
  const snapshot = useRef(order);
  const suppressClick = useRef(false);
  const [draggedId, setDraggedId] = useState<string | null>(null);
  useLayoutEffect(() => {
    if (stop.current && !sameOrder()) stop.current();
  });
  useLayoutEffect(
    () => () => {
      stop.current?.(true);
    },
    [],
  );

  function sameOrder() {
    return (
      latest.current.enabled &&
      snapshot.current.length === latest.current.order.length &&
      snapshot.current.every(
        (tab, index) =>
          tab.id === latest.current.order[index]?.id &&
          tab.group === latest.current.order[index]?.group,
      )
    );
  }

  function start(event: PointerEvent, id: string) {
    if (event.pointerType === "touch" || event.button !== 0 || !event.isPrimary || stop.current)
      return;
    const element = strip.current!;
    const control = event.currentTarget as HTMLElement;
    const elements = [...element.querySelectorAll<HTMLElement>(".chat-tab")];
    const positions = elements.map((tab) => {
      const { left, right } = tab.getBoundingClientRect();
      return {
        id: tab.dataset.tabId!,
        left: left + element.scrollLeft,
        right: right + element.scrollLeft,
      };
    });
    snapshot.current = order;
    const from = positions.findIndex((tab) => tab.id === id);
    if (from < 0) return;
    const group = order[from]!.group;
    const first = order.findIndex((tab) => tab.group === group);
    const last = order.findLastIndex((tab) => tab.group === group);
    // Settling travel on press can move the grabbed tab out from under the pointer.
    // Keep its click, but never turn that displacement into a drag across groups.
    const grab = event.clientX + element.scrollLeft - positions[from]!.left;
    const width = positions[from]!.right - positions[from]!.left;
    const displaced = grab < 0 || grab > width;
    if (displaced) control.setPointerCapture(event.pointerId);
    else if (first === last) return;
    const initialBounds = element.getBoundingClientRect();
    // Transforms must not expand the scroll range or scroll past the dragged tab's group.
    const minScroll = first === 0 ? 0 : Math.max(0, positions[first]!.left - initialBounds.left);
    const contentWidth = element.scrollWidth;
    const contentRight = initialBounds.left + contentWidth;
    const stripEnd = contentWidth - element.clientWidth;
    const groupEnd = positions[last]!.right - initialBounds.right;
    const maxScroll = last === positions.length - 1 ? stripEnd : Math.min(stripEnd, groupEnd);
    const scrollStart = Math.min(element.scrollLeft, minScroll);
    const scrollEnd = Math.max(element.scrollLeft, maxScroll);
    const originX = event.clientX;
    const originY = event.clientY;
    const held = elements[from]!;
    let x = originX;
    let y = originY;
    let to = from;
    let active = false;
    let frame = 0;
    let lastTime = 0;
    let heldOffset = 0;
    let heldPull = 0;
    let paintedScroll = element.scrollLeft;
    const impacts = new Map<HTMLElement, Animation>();
    function clearImpacts() {
      for (const animation of impacts.values()) animation.cancel();
      impacts.clear();
    }
    // Only observe the preference, never tab mutations or drag styling.
    const preferenceObserver = new MutationObserver(() => {
      if (prefersReducedMotion()) clearImpacts();
    });
    preferenceObserver.observe(document.documentElement, {
      attributeFilter: ["data-reduced-motion"],
    });
    suppressClick.current = false;

    function paint(bounds: DOMRect, scrollLeft: number) {
      paintedScroll = scrollLeft;
      // Keep the held tab identifiable at an edge while the content scrolls beneath it.
      const visibleLeft =
        Math.max(bounds.left, Math.min(bounds.right - width, x - grab)) + scrollLeft;
      const left = Math.max(
        positions[first]!.left,
        Math.min(visibleLeft, positions[last]!.right - width),
      );
      const offset = left - positions[from]!.left;
      if (heldOffset !== offset) {
        heldOffset = offset;
        held.style.translate = `${offset}px`;
      }
      // Press into the edge without dragging the scroll bounds with the tab.
      const pull = x - grab + scrollLeft - left;
      if (heldPull !== pull) {
        heldPull = pull;
        const distance = Math.abs(pull);
        const squeeze = 1 - (0.1 * distance) / (distance + 32);
        held.style.setProperty("--tab-drag-scale", `${squeeze} 1`);
        held.style.transformOrigin = pull < 0 ? "left center" : "right center";
      }
      const next = tabDragIndex(positions, from, to, x + scrollLeft, grab, first, last);
      if (next === to) return;
      // A tab moving with the pointer shouldn't make every neighbor recalculate styles.
      elements.forEach((tab, index) => {
        if (index === from) return;
        const offset = tabDragOffset(positions, from, next, index);
        if (offset === tabDragOffset(positions, from, to, index)) return;
        impacts.get(tab)?.cancel();
        if (!prefersReducedMotion()) {
          const impact = tab.animate(
            [
              { scale: "1 1" },
              { scale: "1 0.62", offset: 0.2 },
              { scale: "1 1.13", offset: 0.55 },
              { scale: "1 1" },
            ],
            { duration: 180, easing: "ease-out" },
          );
          impacts.set(tab, impact);
          impact.onfinish = impact.oncancel = () => {
            if (impacts.get(tab) === impact) impacts.delete(tab);
          };
        }
        // Open the gap immediately. Only the last few pixels travel on the spring.
        const travel = Math.sign(offset) * Math.min(Math.abs(offset), neighborTravel);
        tab.style.transform = offset ? `translateX(${offset - travel}px)` : "";
        tab.style.translate = travel ? `${travel}px` : "";
        tab.style.setProperty(
          "--tab-neighbor-easing",
          positions[index]!.right + offset + neighborTravel >= contentRight ? "ease-out" : "",
        );
      });
      to = next;
    }
    function velocity(bounds: DOMRect, scrollLeft: number) {
      if (x < bounds.left || x > bounds.right || y < bounds.top || y > bounds.bottom) return 0;
      const edge = Math.min(32, bounds.width / 4);
      if (x < bounds.left + edge && scrollLeft > scrollStart)
        return -480 * (1 - (x - bounds.left) / edge);
      if (x > bounds.right - edge && scrollLeft < scrollEnd)
        return 480 * (1 - (bounds.right - x) / edge);
      return 0;
    }
    function tick(time: number) {
      frame = 0;
      const bounds = element.getBoundingClientRect();
      let scrollLeft = element.scrollLeft;
      const speed = velocity(bounds, scrollLeft);
      if (!speed) return;
      element.scrollLeft = Math.max(
        scrollStart,
        Math.min(scrollEnd, scrollLeft + (speed * Math.min(time - lastTime, 32)) / 1000),
      );
      scrollLeft = element.scrollLeft;
      lastTime = time;
      paint(bounds, scrollLeft);
      if (velocity(bounds, scrollLeft)) frame = requestAnimationFrame(tick);
    }
    function updateScroll(speed: number) {
      if (!speed) {
        cancelAnimationFrame(frame);
        frame = 0;
      } else if (!frame) {
        lastTime = performance.now();
        frame = requestAnimationFrame(tick);
      }
    }
    function move(event: PointerEvent) {
      if (event.pointerId !== pointerId) return;
      x = event.clientX;
      y = event.clientY;
      if (!active) {
        if (Math.hypot(x - originX, y - originY) < 5) return;
        suppressClick.current = true;
        if (displaced) return;
        active = true;
        control.setPointerCapture(pointerId);
        setDraggedId(id);
        element.style.setProperty("--tab-drag-spring", dragSpring);
        element.classList.add("is-reordering");
        held.classList.add("is-dragging");
      }
      const bounds = element.getBoundingClientRect();
      const scrollLeft = element.scrollLeft;
      paint(bounds, scrollLeft);
      updateScroll(velocity(bounds, scrollLeft));
    }
    function finish(commit: boolean, unmount = false) {
      stop.current = null;
      cancelAnimationFrame(frame);
      preferenceObserver.disconnect();
      clearImpacts();
      window.removeEventListener("pointermove", move);
      window.removeEventListener("pointerup", up);
      window.removeEventListener("pointercancel", cancel);
      window.removeEventListener("keydown", key, true);
      window.removeEventListener("blur", cancel);
      element.removeEventListener("scroll", scroll);
      control.removeEventListener("lostpointercapture", cancel);
      if (control.hasPointerCapture(pointerId)) control.releasePointerCapture(pointerId);
      try {
        if (active && !unmount && sameOrder()) {
          const next = positions[to < from ? to : to + 1];
          // Sample the painted positions before clearing either a drop or a cancellation.
          latest.current.onRelease(id, commit ? { beforeId: next?.id ?? null } : null);
        }
      } finally {
        element.classList.remove("is-reordering");
        element.style.removeProperty("--tab-drag-spring");
        held.classList.remove("is-dragging");
        held.style.removeProperty("--tab-drag-scale");
        held.style.removeProperty("transform-origin");
        elements.forEach((tab) => {
          tab.style.removeProperty("transform");
          tab.style.removeProperty("translate");
          tab.style.removeProperty("--tab-neighbor-easing");
        });
        if (!unmount) setDraggedId(null);
      }
    }
    function up(event: PointerEvent) {
      if (event.pointerId !== pointerId) return;
      x = event.clientX;
      y = event.clientY;
      const bounds = element.getBoundingClientRect();
      // Allow the same small vertical drift afforded by the header padding. The strip's
      // horizontal bounds still protect the neighboring launcher and header controls.
      const inside =
        x >= bounds.left &&
        x <= bounds.right &&
        y >= bounds.top - dropPaddingY &&
        y <= bounds.bottom + dropPaddingY;
      if (active && inside) paint(bounds, element.scrollLeft);
      finish(inside);
    }
    function cancel(event: Event) {
      if (event instanceof PointerEvent && event.pointerId !== pointerId) return;
      finish(false);
    }
    function key(event: KeyboardEvent) {
      if (event.key !== "Escape") return;
      event.preventDefault();
      event.stopPropagation();
      finish(false);
    }
    function scroll() {
      if (!active) return;
      let scrollLeft = element.scrollLeft;
      if (scrollLeft === paintedScroll) return;
      if (scrollLeft < scrollStart || scrollLeft > scrollEnd) {
        element.scrollLeft = Math.max(scrollStart, Math.min(scrollEnd, scrollLeft));
        scrollLeft = element.scrollLeft;
      }
      const bounds = element.getBoundingClientRect();
      paint(bounds, scrollLeft);
      updateScroll(velocity(bounds, scrollLeft));
    }
    const pointerId = event.pointerId;
    stop.current = (unmount = false) => finish(false, unmount);
    window.addEventListener("pointermove", move);
    window.addEventListener("pointerup", up);
    window.addEventListener("pointercancel", cancel);
    window.addEventListener("keydown", key, true);
    window.addEventListener("blur", cancel);
    element.addEventListener("scroll", scroll);
    control.addEventListener("lostpointercapture", cancel);
  }

  return {
    strip,
    draggedId,
    start,
    resetClick() {
      if (!stop.current) suppressClick.current = false;
    },
    suppressClick(event: MouseEvent) {
      if (!suppressClick.current || event.detail === 0) return;
      suppressClick.current = false;
      event.preventDefault();
      event.stopPropagation();
    },
  };
}
