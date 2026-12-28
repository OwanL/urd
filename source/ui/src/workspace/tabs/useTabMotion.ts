import type { RefObject } from "preact";
import { useCallback, useLayoutEffect, useRef } from "preact/hooks";
import { springEasing } from "../../controls/SpringEasing.ts";
import { prefersReducedMotion } from "../../preferences/MotionPreference.ts";
import { readVisibleTab } from "./TabVisibility.ts";

interface TabPosition {
  element: HTMLElement;
  left: number;
  width: number;
  group: string | undefined;
}

const tabTravel = { duration: 300, easing: springEasing(0.72) };
const handoffTravel = { duration: 300, easing: springEasing(0.86) };
const reorderTravel = { duration: 140 };
const boundedTravel = { ...tabTravel, easing: "cubic-bezier(0.15, 0.8, 0.2, 1)" };
const landingSpring = springEasing(0.48);
const landingCompression = 0.82;
const titleSwap = { duration: 180, easing: "cubic-bezier(0.2, 0.7, 0.3, 1)" };
const tabExit = { duration: 155 };
const tabExitFrames: Keyframe[] = [
  { transform: "none", opacity: 1, easing: "ease-out" },
  { offset: 0.32, transform: "translateY(2px) scale(0.98, 0.78)", opacity: 1 },
  { offset: 0.6, transform: "scale(0.89, 1.04)", opacity: 0.82 },
  { transform: "translateY(3px) scale(0.67, 0.68)", opacity: 0 },
];

interface TabMotionOptions {
  strip: RefObject<HTMLDivElement | null>;
  slot: RefObject<HTMLDivElement | null>;
  launcher?: RefObject<HTMLButtonElement | null>;
  layout: string;
  stripIds: readonly string[];
  working: string;
  attached: string | null;
  activeId: string | null;
  closingIds?: ReadonlySet<string>;
  dragging: boolean;
  enabled: boolean;
}

function tabCenter(tab: HTMLElement) {
  const bounds = tab.getBoundingClientRect();
  return bounds.left + bounds.width / 2;
}

export function useTabMotion({
  strip,
  slot,
  launcher,
  layout,
  stripIds,
  working,
  attached,
  activeId,
  closingIds,
  dragging,
  enabled,
}: TabMotionOptions) {
  const previous = useRef<{
    layout: string;
    working: string;
    attached: string | null;
    activeId: string | null;
    positions: Map<string, TabPosition>;
    enabled: boolean;
  } | null>(null);
  const animations = useRef(new Map<HTMLElement, Animation>());
  const previews = useRef(new Map<string, { tab: HTMLElement; root: HTMLElement }>());
  const landing = useRef<Animation | null>(null);
  const pendingReorder = useRef<{
    id: string;
    order: readonly string[];
    centers: Map<string, number>;
    edgeScale: number;
  } | null>(null);

  function captureReorder(id: string) {
    const element = strip.current;
    if (!enabled || prefersReducedMotion() || !element) return;
    const origin = element.getBoundingClientRect().left - element.scrollLeft;
    const tabs = [...element.querySelectorAll<HTMLElement>(".chat-tab")];
    const held = tabs.find(
      (tab) => tab.dataset.tabId === id && tab.classList.contains("is-dragging"),
    );
    const edgeScale = held ? Number.parseFloat(getComputedStyle(held).scale) || 1 : 1;
    const centers = new Map(tabs.map((tab) => [tab.dataset.tabId!, tabCenter(tab) - origin]));
    return (order: readonly string[]) => {
      pendingReorder.current = { id, order, centers, edgeScale };
    };
  }

  const reorder = pendingReorder.current;
  const committed = previous.current;
  // Selecting a chat (including cycling working sessions) is not a strip rearrangement.
  const switching = committed?.activeId !== activeId && committed?.layout === layout;
  const moving =
    enabled && committed?.enabled && !switching && !dragging && !prefersReducedMotion();
  const workingChanged =
    !!committed && (committed.working !== working || committed.attached !== attached);
  const workingIds = new Set(working.split(","));
  const previousWorking = new Set(committed?.working.split(","));
  const remaining = moving && committed.layout !== layout ? new Set(stripIds) : null;
  // Read from the committed DOM before Preact moves tabs between containers.
  const attaching = moving && attached && committed.attached !== attached;
  const swapping = !!attaching && committed.attached !== null;
  const docking =
    attaching && !swapping ? readVisibleTab(committed.positions.get(attached)?.element) : null;
  const dockFrom = docking && !docking.clip ? docking.bounds : undefined;
  const launchFrom =
    attaching && !swapping && previousWorking.has(attached)
      ? launcher?.current?.getBoundingClientRect()
      : undefined;
  const detached = moving && committed.attached !== attached ? committed.attached : null;
  const oldAttached = detached ? slot.current?.querySelector<HTMLElement>(".chat-tab") : null;
  const returnFrom = oldAttached?.getBoundingClientRect();
  const removed = remaining
    ? [...committed!.positions].filter(([id]) => !remaining.has(id) && id !== attached)
    : [];
  const departures = removed.map(([id, { element }]) => {
    const visible = readVisibleTab(element);
    return { id, element, visible: visible?.clip && !closingIds?.has(id) ? null : visible };
  });
  if (detached && oldAttached && returnFrom && !swapping && !stripIds.includes(detached)) {
    departures.push({
      id: detached,
      element: oldAttached,
      visible: closingIds?.has(detached)
        ? readVisibleTab(oldAttached)
        : { bounds: returnFrom, clip: null },
    });
  }
  const isOrdinary = (id: string) => !workingIds.has(id) && !closingIds?.has(id);
  const wasOverflowing = !!strip.current && strip.current.scrollWidth > strip.current.clientWidth;
  // Use one coordinate space across the working slot and the strip, including unfinished travel.
  const viewport =
    moving && (remaining || workingChanged) ? strip.current?.getBoundingClientRect() : null;
  const oldLefts = new Map<string, number>();
  if (viewport && committed) {
    for (const [id, { element }] of committed.positions) {
      const bounds = element.getBoundingClientRect();
      if (bounds.right > viewport.left && bounds.left < viewport.right)
        oldLefts.set(id, bounds.left);
    }
  }
  if (detached && returnFrom) oldLefts.set(detached, returnFrom.left);

  const cancelMotion = useCallback(() => {
    landing.current?.cancel();
    landing.current = null;
    pendingReorder.current = null;
    for (const animation of animations.current.values()) animation.cancel();
    animations.current.clear();
    for (const { root } of previews.current.values()) root.remove();
    previews.current.clear();
  }, []);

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
    const before = previous.current;
    if (
      !reorder &&
      before?.layout === layout &&
      !workingChanged &&
      before.activeId === activeId &&
      before.enabled === enabled
    )
      return;
    for (const [tab, animation] of animations.current) {
      if (tab.isConnected) continue;
      animations.current.delete(tab);
      animation.cancel();
    }
    const positions = new Map(
      [...element.querySelectorAll<HTMLElement>(".chat-tab")].map((tab) => [
        tab.dataset.tabId!,
        { element: tab, left: tab.offsetLeft, width: tab.offsetWidth, group: tab.dataset.tabGroup },
      ]),
    );
    previous.current = { layout, working, attached, activeId, positions, enabled };
    function removePreview(id: string) {
      const preview = previews.current.get(id);
      if (!preview) return;
      previews.current.delete(id);
      animations.current.get(preview.tab)?.cancel();
      preview.root.remove();
    }
    for (const id of previews.current.keys()) {
      if (id === attached || positions.has(id)) removePreview(id);
    }
    if (!dragging && pendingReorder.current === reorder) pendingReorder.current = null;
    if (!moving || !before?.enabled) return;

    const local =
      reorder?.order.length === positions.size &&
      [...positions.keys()].every((id, index) => id === reorder.order[index])
        ? reorder
        : null;
    const selected = activeId !== before.activeId ? activeId : null;
    if (activeId !== before.activeId) landing.current?.cancel();
    const oldOrder = [...before.positions.keys()].filter((id) => positions.has(id));
    const newOrder = [...positions.keys()].filter((id) => before.positions.has(id));
    const regrouped = new Set(
      newOrder.filter((id) => before.positions.get(id)?.group !== positions.get(id)?.group),
    );
    // On unpin, move neighbours in the same layout pass as the width change.
    // Composited translations can paint a frame ahead and open a temporary gap.
    const unpinning = new Set(
      [...regrouped].filter((id) => before.positions.get(id)?.group === "pinned"),
    );
    const oldIndices = new Map(oldOrder.map((id, index) => [id, index]));
    let moved: string | undefined;
    let distance = 0;
    if (!local)
      newOrder.forEach((id, index) => {
        const offset = Math.abs(index - oldIndices.get(id)!);
        if (offset > distance) {
          moved = id;
          distance = offset;
        }
      });
    const arranged = !!local || !!moved || !!regrouped.size;
    const added = positions.size - newOrder.length;
    const gapDelay = departures.some(({ id, visible }) => visible && closingIds?.has(id)) ? 45 : 0;

    function land(tab: HTMLElement) {
      if (animations.current.has(tab)) return; // Travel already supplies the accent.
      landing.current = tab.animate(
        [
          { scale: "1", easing: "ease-out" },
          { offset: 0.2, scale: `1 ${landingCompression}`, easing: landingSpring },
          { scale: "1" },
        ],
        210,
      );
    }

    function animate(
      tab: HTMLElement,
      frames: Keyframe[],
      timing: KeyframeAnimationOptions,
      onEnd?: () => void,
    ) {
      const accent = landing.current?.effect;
      if (accent instanceof KeyframeEffect && accent.target === tab) landing.current?.cancel();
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
        accent?: boolean;
        delay?: number;
        travel?: KeyframeAnimationOptions;
        edgeScale?: number;
        fromWidth?: number | undefined;
      } = {},
    ) {
      const { fade, accent, delay = 0, travel = tabTravel, edgeScale = 1 } = options;
      const reorder = travel === reorderTravel;
      const height =
        edgeScale < 1 || travel === handoffTravel ? 1 : accent ? landingCompression : 0.89;
      const layer = accent && !fade ? { zIndex: "1" } : {};
      // Working has a minimum title width. Keep the destination space reserved as it changes.
      const { fromWidth = 0 } = options;
      const targetWidth = fromWidth ? tab.getBoundingClientRect().width : 0;
      // The joined tab drops one border. Animating that pixel alone would flash an ellipsis.
      const resize = Math.abs(fromWidth - targetWidth) > 1;
      function size(width: number) {
        return {
          minInlineSize: `${width}px`,
          maxInlineSize: `${width}px`,
          marginInlineEnd: `${targetWidth - width}px`,
          "--tab-title-white-space": "nowrap",
        };
      }
      const finalSize = resize ? { offset: 1, ...size(targetWidth) } : null;
      const position = unpinning.size && !reorder ? "left" : "translate";
      const frames: Keyframe[] = [
        {
          [position]: `${offset}px`,
          scale: `${edgeScale} ${height}`,
          ...layer,
          ...(resize && size(fromWidth)),
          ...(fade && { opacity: 0.4 }),
          ...(reorder && { easing: landingSpring }),
        },
        {
          [position]: "0px",
          scale: "1",
          ...layer,
          ...finalSize,
          ...(fade && { opacity: 1 }),
        },
      ];
      // Repeat only the size at offset 1 so the spring can overshoot in position but not width.
      if (finalSize) frames.push(finalSize);
      if (reorder) {
        // Leave headroom for overshoot without growing beyond the layout width.
        const remaining = 0.18;
        frames.splice(1, 0, {
          offset: 0.75,
          translate: `${offset * remaining}px`,
          scale: `${1 - (1 - edgeScale) * remaining} ${1 - (1 - height) * remaining}`,
          easing: "ease-out",
          ...layer,
        });
      }
      animate(tab, frames, { ...travel, delay, fill: "backwards" });
    }

    const attachedTab = destination.querySelector<HTMLElement>(".chat-tab");
    if (attached && attachedTab) {
      if (swapping) {
        const title = attachedTab.querySelector<HTMLElement>(".tab-title");
        if (title)
          animate(
            title,
            [
              { translate: "8px", opacity: 0 },
              { translate: "0px", opacity: 1 },
            ],
            titleSwap,
          );
      } else if (before.attached !== attached) {
        const { left } = attachedTab.getBoundingClientRect();
        const from =
          dockFrom?.left ?? (launchFrom?.width ? launchFrom.left + launchFrom.width / 2 : left);
        settleTab(attachedTab, from - left, {
          accent: true,
          fade: !dockFrom,
          travel: handoffTravel,
          fromWidth: dockFrom?.width,
        });
      } else if (attached === selected) land(attachedTab);
    }

    const changed = arranged || removed.length > 0 || workingChanged;
    // `scrollWidth` includes transformed overflow; layout edges do not.
    const last = [...positions.values()].at(-1);
    const layoutWidth = last ? last.left + last.width : 0;
    const overflowing = layoutWidth > element.clientWidth;
    const end = Math.max(element.clientWidth, layoutWidth);
    // When Working grows, bring the scrollport along rather than clipping its first tabs.
    if (changed) animations.current.get(element)?.cancel();
    const leftEdge = element.getBoundingClientRect().left;
    const shift =
      changed && viewport && !overflowing && !local ? Math.min(0, viewport.left - leftEdge) : 0;
    if (shift) animate(element, [{ translate: `${shift}px` }, { translate: "0px" }], handoffTravel);
    const scroll = element.scrollLeft;
    const originX = leftEdge + shift - scroll;
    const visibleEnd = scroll + element.clientWidth;
    const travel = local
      ? reorderTravel
      : arranged || workingChanged || shift
        ? handoffTravel
        : null;
    for (const [id, { element: tab, left, width }] of positions) {
      const accent =
        id === selected ||
        local?.id === id ||
        regrouped.has(id) ||
        (!regrouped.size && id === moved);
      const returning = id === before.attached || previousWorking.has(id);
      const entering = !before.positions.has(id) && (returning || accent || added === 1);
      const right = left + width;
      const center = (left + right) / 2;
      const from = oldLefts.get(id);
      let offset = 0;
      if (local) offset = (local.centers.get(id) ?? center) - center;
      else if (changed && (!overflowing || (arranged && left < visibleEnd && right > scroll))) {
        if (from !== undefined) offset = from - originX - left;
        else if (entering && returning) offset = -8;
      }
      // Even a positive starting offset must fit within the strip's real layout.
      offset = Math.min(offset, end - right);
      if (Math.abs(offset) >= 0.5 || entering || unpinning.has(id) || local?.id === id) {
        settleTab(tab, offset, {
          accent: accent || entering,
          travel: travel ?? (offset < 0 && right - offset >= end ? boundedTravel : tabTravel),
          fromWidth:
            id === before.attached && !overflowing
              ? returnFrom?.width
              : unpinning.has(id)
                ? before.positions.get(id)?.width
                : undefined,
          edgeScale: local?.id === id ? local.edgeScale : 1,
          fade: entering && from === undefined,
          delay: entering || local ? 0 : gapDelay,
        });
      } else {
        if (changed) animations.current.get(tab)?.cancel();
        if (accent) land(tab);
      }
    }

    const bar = element.closest(".chat-tab-bar");
    if (!bar || !departures.length) return;
    const origin = bar.getBoundingClientRect();
    const target = launcher?.current?.getBoundingClientRect();
    // A remote bulk removal should not replay an entire row of exits.
    const bulk = departures.filter(({ id }) => isOrdinary(id)).length > 1;
    for (const { id, element: source, visible } of departures) {
      if (!visible?.bounds.width || (bulk && isOrdinary(id))) continue;
      const { bounds, clip } = visible;
      const optimistic = closingIds?.has(id);
      removePreview(id);
      const preview = source.cloneNode(true) as HTMLElement;
      preview.classList.add("chat-tab-departure");
      preview.setAttribute("aria-hidden", "true");
      preview.inert = true;
      preview.removeAttribute("data-tab-id");
      for (const control of preview.querySelectorAll("[id]")) control.removeAttribute("id");
      Object.assign(preview.style, {
        left: `${bounds.left - origin.left}px`,
        top: `${bounds.top - origin.top}px`,
        width: `${bounds.width}px`,
        height: `${bounds.height}px`,
      });
      let root = preview;
      if (clip) {
        // Crop at the original strip edge without scaling the crop with the departing tab.
        root = document.createElement("div");
        root.className = "chat-tab-departure-clip";
        root.style.clipPath = `inset(0 ${origin.right - clip.right}px 0 ${clip.left - origin.left}px)`;
        root.append(preview);
      }
      // In a scrolling strip the next tab can snap into place and cover the exit.
      if (optimistic && (wasOverflowing || clip)) root.classList.add("chat-tab-departure-front");
      // Keep the copy out of the tablist: it must not take part in focus restoration.
      bar.prepend(root);
      previews.current.set(id, { tab: preview, root });
      const flight =
        workingIds.has(id) && target?.width
          ? target.left + target.width / 2 - (bounds.left + bounds.width / 2)
          : undefined;
      const frames =
        flight !== undefined
          ? [
              { transform: "none", opacity: 1, easing: "ease-out" },
              { offset: 0.24, transform: "translateY(1px) scale(0.98, 0.89)", opacity: 1 },
              { transform: `translateX(${flight}px) scale(0.45, 0.75)`, opacity: 0 },
            ]
          : optimistic
            ? tabExitFrames
            : [
                { transform: "none", opacity: 1 },
                { transform: "translateY(2px) scale(0.96, 0.9)", opacity: 0 },
              ];
      const timing =
        flight !== undefined
          ? { duration: 205, easing: "ease-in-out" }
          : optimistic
            ? tabExit
            : { duration: 120, easing: "ease-out" };
      animate(preview, frames, { ...timing, fill: "forwards" }, () => {
        if (previews.current.get(id)?.tab === preview) previews.current.delete(id);
        root.remove();
      });
    }
  });

  return { cancelMotion, captureReorder, animateChanges: moving };
}
