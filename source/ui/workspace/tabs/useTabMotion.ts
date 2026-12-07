import type { RefObject } from "preact";
import { useCallback, useLayoutEffect, useRef } from "preact/hooks";
import { springEasing } from "../../controls/SpringEasing.ts";
import { prefersReducedMotion } from "../../preferences/MotionPreference.ts";

interface TabPosition {
  element: HTMLElement;
  left: number;
}

const tabTravel = { duration: 300, easing: springEasing(0.76) };
const reorderTravel = { ...tabTravel, duration: 140 };
const boundedReorderTravel = { ...reorderTravel, easing: "cubic-bezier(0.15, 0.8, 0.2, 1)" };
const landingSpring = springEasing(0.52);
const tabLanding = { duration: 260 };
const tabExit = { duration: 155 };
const tabExitFrames: Keyframe[] = [
  { transform: "none", opacity: 1, easing: "ease-out" },
  { offset: 0.35, transform: "translateY(2px) scale(0.98, 0.84)", opacity: 1 },
  { offset: 0.63, transform: "scale(0.91, 1.02)", opacity: 0.75 },
  { transform: "translateY(3px) scale(0.75, 0.72)", opacity: 0 },
];

interface TabMotionOptions {
  strip: RefObject<HTMLDivElement | null>;
  slot: RefObject<HTMLDivElement | null>;
  layout: string;
  stripIds: readonly string[];
  working: string;
  attached: string | null;
  activeId: string | null;
  dragging: boolean;
  enabled: boolean;
}

function tabCenter(tab: HTMLElement) {
  const bounds = tab.getBoundingClientRect();
  return bounds.left + bounds.width / 2;
}

function visibleBounds(strip: HTMLElement | null, tab: HTMLElement | undefined) {
  if (!strip || !tab?.isConnected) return null;
  const bounds = tab.getBoundingClientRect();
  const viewport = strip.getBoundingClientRect();
  return bounds.width && bounds.left >= viewport.left && bounds.right <= viewport.right
    ? bounds
    : null;
}

export function useTabMotion({
  strip,
  slot,
  layout,
  stripIds,
  working,
  attached,
  activeId,
  dragging,
  enabled,
}: TabMotionOptions) {
  const previous = useRef<{
    layout: string;
    working: string;
    attached: string | null;
    activeId: string | null;
    positions: Map<string, TabPosition>;
  } | null>(null);
  const animations = useRef(new Map<HTMLElement, Animation>());
  const previews = useRef(new Map<string, HTMLElement>());
  const landing = useRef<Animation | null>(null);
  const pendingReorder = useRef<{
    id: string;
    order: readonly string[];
    centers: Map<string, number>;
    edgeScale: number;
  } | null>(null);

  function captureReorder(id: string, order: readonly string[]) {
    const element = strip.current;
    if (!enabled || prefersReducedMotion() || !element) return;
    const origin = element.getBoundingClientRect().left - element.scrollLeft;
    const tabs = [...element.querySelectorAll<HTMLElement>(".chat-tab")];
    const held = tabs.find(
      (tab) => tab.dataset.tabId === id && tab.classList.contains("is-dragging"),
    );
    const edgeScale = held ? Number.parseFloat(getComputedStyle(held).scale) || 1 : 1;
    const centers = new Map(tabs.map((tab) => [tab.dataset.tabId!, tabCenter(tab) - origin]));
    return () => {
      pendingReorder.current = { id, order, centers, edgeScale };
    };
  }

  const reorder = pendingReorder.current;
  const committed = previous.current;
  const moving = enabled && !dragging && !prefersReducedMotion();
  const workingChanged =
    !!committed && (committed.working !== working || committed.attached !== attached);
  const workingIds = working.split(",");
  const remaining = moving && committed?.layout !== layout ? new Set(stripIds) : null;
  const removed =
    committed && remaining
      ? [...committed.positions].filter(
          ([id]) => !remaining.has(id) && id !== attached && !workingIds.includes(id),
        )
      : [];
  // One exit reads as a press. Bulk updates should not replay a whole row of departures.
  const departure = removed.length === 1 ? removed[0] : undefined;
  const departureBounds = visibleBounds(strip.current, departure?.[1].element);
  const wasOverflowing =
    (removed.length > 0 || workingChanged) &&
    !!strip.current &&
    strip.current.scrollWidth > strip.current.clientWidth;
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
      ? workingIds.flatMap((id) => {
          const tab = committed.positions.get(id)?.element;
          const bounds = visibleBounds(strip.current, tab);
          const title = tab?.querySelector(".tab-title")?.textContent;
          return bounds && title ? [{ id, bounds, title }] : [];
        })
      : null;

  const cancelMotion = useCallback(() => {
    landing.current?.cancel();
    landing.current = null;
    pendingReorder.current = null;
    for (const animation of animations.current.values()) animation.cancel();
    animations.current.clear();
    for (const preview of previews.current.values()) preview.remove();
    previews.current.clear();
    slot.current?.classList.remove("is-docking");
  }, [slot]);

  useLayoutEffect(() => {
    if (!enabled) return;
    const observer = new MutationObserver(() => {
      if (prefersReducedMotion()) cancelMotion();
    });
    observer.observe(document.documentElement, { attributeFilter: ["data-reduced-motion"] });
    return () => {
      observer.disconnect();
      cancelMotion();
    };
  }, [cancelMotion, enabled]);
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
    const overflowing = element.scrollWidth > element.clientWidth;
    previous.current = { layout, working, attached, activeId, positions };
    if (before?.attached !== attached) destination.classList.remove("is-docking");
    for (const [id, preview] of previews.current) {
      if (id === attached || positions.has(id)) animations.current.get(preview)?.cancel();
    }
    pendingReorder.current = null;
    if (!moving || !before) return;

    const reordered =
      reorder &&
      reorder.order.length === positions.size &&
      [...positions.keys()].every((id, index) => id === reorder.order[index]);
    if (reordered || activeId !== before.activeId) {
      landing.current?.cancel();
      const tab = reordered
        ? positions.get(reorder.id)?.element
        : !activeId
          ? null
          : activeId === attached
            ? destination.querySelector<HTMLElement>(".chat-tab")
            : positions.get(activeId)?.element;
      const layer = reordered ? { zIndex: "1" } : {};
      const frames =
        reordered && reorder.edgeScale < 1
          ? [
              { scale: `${reorder.edgeScale} 1`, easing: landingSpring, ...layer },
              // Leave headroom for the overshoot without growing past the tab's layout width.
              {
                offset: 0.75,
                scale: `${1 - 0.18 * (1 - reorder.edgeScale)} 1`,
                easing: "ease-out",
                ...layer,
              },
              { scale: "1", ...layer },
            ]
          : [
              { scale: "1", easing: "ease-out", ...layer },
              {
                offset: reordered ? 0.17 : 0.22,
                scale: reordered ? "0.995 0.96" : "0.99 0.93",
                easing: landingSpring,
                ...layer,
              },
              { scale: "1", ...layer },
            ];
      landing.current =
        tab?.animate(frames, reordered ? reorderTravel.duration : tabLanding) ?? null;
    }

    function animate(
      tab: HTMLElement,
      frames: Keyframe[],
      timing: KeyframeAnimationOptions,
      onEnd?: () => void,
    ) {
      animations.current.get(tab)?.cancel();
      const animation = tab.animate(frames, timing);
      animations.current.set(tab, animation);
      animation.onfinish = animation.oncancel = () => {
        if (animations.current.get(tab) !== animation) return;
        animations.current.delete(tab);
        onEnd?.();
      };
    }

    function settleTab(
      tab: HTMLElement,
      offset: number,
      options: {
        fade?: boolean;
        delay?: number;
        travel?: typeof tabTravel;
        onEnd?: () => void;
      } = {},
    ) {
      const { fade, delay = 0, travel = tabTravel, onEnd } = options;
      animate(
        tab,
        [
          { translate: `${offset}px`, ...(fade && { opacity: 0 }) },
          { translate: "0px", ...(fade && { opacity: 1 }) },
        ],
        { ...travel, delay, fill: "backwards" },
        onEnd,
      );
    }

    if (reordered) {
      for (const { element: tab } of positions.values()) animations.current.get(tab)?.cancel();
      const origin = element.getBoundingClientRect().left - element.scrollLeft;
      const end = element.scrollWidth;
      const offsets = [...positions].map(([id, { element: tab, left }]) => {
        const center = tabCenter(tab) - origin;
        const offset = (reorder.centers.get(id) ?? center) - center;
        // Don't let overshoot at the far edge extend the strip's scroll range.
        const bounded = offset < 0 && left + tab.offsetWidth - offset >= end;
        return { tab, offset, bounded };
      });
      for (const { tab, offset, bounded } of offsets)
        if (Math.abs(offset) >= 0.5)
          settleTab(tab, offset, { travel: bounded ? boundedReorderTravel : reorderTravel });
    }
    if (!removed.length && !workingChanged) return;

    if (dockFrom !== undefined) {
      const tab = destination.querySelector<HTMLElement>(".chat-tab");
      const bounds = tab?.getBoundingClientRect();
      if (tab && bounds?.width && dockFrom !== bounds.left) {
        destination.classList.add("is-docking");
        settleTab(tab, dockFrom - bounds.left, {
          onEnd: () => destination.classList.remove("is-docking"),
        });
      }
    }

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
          settleTab(tab.element, overflowing ? 0 : offset, { fade: true });
        }
      } else if (!wasOverflowing && !overflowing && old.left !== tab.left) {
        // Use offsets inside the strip: the launcher and slot animate their own widths.
        const currentOffset = animations.current.has(tab.element)
          ? Number.parseFloat(getComputedStyle(tab.element).translate) || 0
          : 0;
        settleTab(tab.element, old.left + currentOffset - tab.left, {
          delay: departureBounds ? 45 : 0,
        });
      }
    }

    function animateExit(id: string, preview: HTMLElement) {
      const previousPreview = previews.current.get(id);
      if (previousPreview) animations.current.get(previousPreview)?.cancel();
      previews.current.set(id, preview);
      animate(preview, tabExitFrames, { ...tabExit, fill: "forwards" }, () => {
        if (previews.current.get(id) === preview) previews.current.delete(id);
        preview.remove();
      });
    }

    const bar = element.closest(".chat-tab-bar");
    if (departure && departureBounds && bar) {
      const [id, { element: source }] = departure;
      const preview = source.cloneNode(true) as HTMLElement;
      preview.classList.add("chat-tab-departure");
      preview.setAttribute("aria-hidden", "true");
      preview.inert = true;
      preview.removeAttribute("data-tab-id");
      for (const control of preview.querySelectorAll("[id]")) control.removeAttribute("id");
      const origin = bar.getBoundingClientRect();
      Object.assign(preview.style, {
        left: `${departureBounds.left - origin.left}px`,
        top: `${departureBounds.top - origin.top}px`,
        width: `${departureBounds.width}px`,
        height: `${departureBounds.height}px`,
      });
      // Keep the copy out of the tablist: it must not take part in focus restoration.
      bar.prepend(preview);
      animateExit(id, preview);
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
      // The regular tab is already gone, so menus and keyboard navigation see the new layout.
      animateExit(id, preview);
    }
  }, [
    strip,
    slot,
    layout,
    working,
    attached,
    activeId,
    moving,
    reorder,
    workingChanged,
    removed.length,
    departure,
    departureBounds,
    wasOverflowing,
    dockFrom,
    returnFrom,
    leaving,
  ]);

  return { cancelMotion, captureReorder };
}
