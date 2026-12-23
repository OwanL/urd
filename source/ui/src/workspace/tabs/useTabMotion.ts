import type { RefObject } from "preact";
import { useCallback, useLayoutEffect, useRef } from "preact/hooks";
import { springEasing } from "../../controls/SpringEasing.ts";
import { prefersReducedMotion } from "../../preferences/MotionPreference.ts";
import { readVisibleTab } from "./TabVisibility.ts";

interface TabPosition {
  element: HTMLElement;
  left: number;
  group: string | undefined;
}

const tabTravel = { duration: 300, easing: springEasing(0.72) };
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
  const dockFrom = docking && !docking.clip ? docking.bounds.left : undefined;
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
  const oldLefts = new Map<string, number>();
  if (remaining && !wasOverflowing) {
    for (const [id, { element }] of committed!.positions) {
      const currentOffset = animations.current.has(element)
        ? Number.parseFloat(getComputedStyle(element).translate) || 0
        : 0;
      oldLefts.set(id, element.offsetLeft + currentOffset);
    }
  }

  const cancelMotion = useCallback(() => {
    landing.current?.cancel();
    landing.current = null;
    pendingReorder.current = null;
    for (const animation of animations.current.values()) animation.cancel();
    animations.current.clear();
    for (const { root } of previews.current.values()) root.remove();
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
        { element: tab, left: tab.offsetLeft, group: tab.dataset.tabGroup },
      ]),
    );
    const overflowing = element.scrollWidth > element.clientWidth;
    previous.current = { layout, working, attached, activeId, positions, enabled };
    if (before?.attached !== attached) destination.classList.remove("is-docking");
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
    const questionGroupChanged = [...positions].some(
      ([id, { group }]) =>
        (group === "waiting") !== (before.positions.get(id)?.group === "waiting"),
    );
    if (questionGroupChanged) {
      // Commit drag targets with the question group, not after tabs travel across its boundary.
      for (const { element: tab } of positions.values()) {
        const animation = animations.current.get(tab);
        animations.current.delete(tab);
        animation?.cancel();
      }
    }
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
        onEnd?: () => void;
      } = {},
    ) {
      const { fade, accent, delay = 0, travel = tabTravel, edgeScale = 1, onEnd } = options;
      const reorder = travel === reorderTravel;
      const height = edgeScale < 1 ? 1 : accent ? landingCompression : 0.89;
      const layer = reorder && accent ? { zIndex: "1" } : {};
      const frames: Keyframe[] = [
        {
          translate: `${offset}px`,
          scale: `${edgeScale} ${height}`,
          ...layer,
          ...(fade && { opacity: 0.4 }),
          ...(reorder && { easing: landingSpring }),
        },
        { translate: "0px", scale: "1", ...layer, ...(fade && { opacity: 1 }) },
      ];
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
      animate(tab, frames, { ...travel, delay, fill: "backwards" }, onEnd);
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
          dockFrom ?? (launchFrom?.width ? launchFrom.left + launchFrom.width / 2 : left);
        if (Math.abs(from - left) >= 0.5) destination.classList.add("is-docking");
        settleTab(attachedTab, from - left, {
          accent: true,
          fade: dockFrom === undefined,
          onEnd: () => destination.classList.remove("is-docking"),
        });
      } else if (attached === selected) land(attachedTab);
    }

    const fromWorking = (id: string) => id === before.attached || previousWorking.has(id);
    const returned = [...positions.keys()].some(
      (id) => !before.positions.has(id) && fromWorking(id),
    );
    const changed = arranged || returned || removed.length > 0;
    // `scrollWidth` includes transformed overflow; layout edges do not.
    const last = [...positions.values()].at(-1);
    const end = Math.max(element.clientWidth, last ? last.left + last.element.offsetWidth : 0);
    for (const [id, { element: tab, left }] of positions) {
      const accent =
        id === selected ||
        local?.id === id ||
        regrouped.has(id) ||
        (!regrouped.size && id === moved);
      const returning = fromWorking(id);
      const entering = !before.positions.has(id) && (returning || accent || added === 1);
      const right = left + tab.offsetWidth;
      const center = (left + right) / 2;
      let offset = 0;
      if (!questionGroupChanged) {
        if (entering && returning && !overflowing) {
          const from = id === before.attached ? returnFrom?.left : undefined;
          offset = from === undefined ? -8 : from - tab.getBoundingClientRect().left;
        } else if (local) offset = (local.centers.get(id) ?? center) - center;
        else if (changed && !overflowing) offset = (oldLefts.get(id) ?? left) - left;
      }
      // Even a positive starting offset must fit within the strip's real layout.
      offset = Math.min(offset, end - right);
      if (Math.abs(offset) >= 0.5 || entering || local?.id === id) {
        settleTab(tab, offset, {
          accent: accent || entering,
          travel:
            !entering && arranged
              ? reorderTravel
              : offset < 0 && right - offset >= end
                ? boundedTravel
                : tabTravel,
          edgeScale: local?.id === id ? local.edgeScale : 1,
          fade: entering,
          delay: entering || local ? 0 : gapDelay,
        });
      } else if (accent) land(tab);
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
