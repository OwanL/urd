import type { RefObject } from "preact";
import { useCallback, useLayoutEffect, useRef } from "preact/hooks";
import { prefersReducedMotion } from "../../preferences/MotionPreference.ts";
import { tabDeparture, tabLanding, tabSettle } from "./TabMotion.ts";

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

interface CommittedTabs {
  layout: string;
  working: string;
  attached: string | null;
  activeId: string | null;
  enabled: boolean;
  positions: Map<string, { tab: HTMLElement; pinned: boolean }>;
}

interface Reorder {
  id: string;
  order: readonly string[];
  centers: Map<string, number>;
  edgeScale: number;
}

interface Departure {
  id: string;
  tab: HTMLElement;
  bounds: DOMRect;
  kind: "working" | "optimistic" | "removed";
}

type Animations = Map<HTMLElement, { animation: Animation; cleanup: (() => void) | undefined }>;

function cancelAnimation(animations: Animations, tab: HTMLElement) {
  const motion = animations.get(tab);
  if (!motion) return;
  animations.delete(tab);
  motion.animation.cancel();
  motion.cleanup?.();
}

function animate(
  animations: Animations,
  tab: HTMLElement,
  { frames, timing }: { frames: Keyframe[]; timing: KeyframeAnimationOptions },
  cleanup?: () => void,
) {
  cancelAnimation(animations, tab);
  const animation = tab.animate(frames, timing);
  animations.set(tab, { animation, cleanup });
  animation.onfinish = animation.oncancel = () => {
    if (animations.get(tab)?.animation !== animation) return;
    animations.delete(tab);
    cleanup?.();
  };
}

function visibleBounds(viewport: DOMRect, tab: HTMLElement | undefined) {
  if (!tab?.isConnected) return;
  const bounds = tab.getBoundingClientRect();
  if (bounds.width && bounds.left >= viewport.left && bounds.right <= viewport.right) return bounds;
}

function captureTransition(
  before: CommittedTabs,
  strip: HTMLElement,
  slot: HTMLElement,
  launcher: HTMLElement | null | undefined,
  animations: Animations,
  layout: string,
  stripIds: readonly string[],
  working: string,
  attached: string | null,
  closingIds: ReadonlySet<string> | undefined,
) {
  const viewport = strip.getBoundingClientRect();
  const overflowing = strip.scrollWidth > strip.clientWidth;
  const lefts = new Map<string, number>();
  const departures: Departure[] = [];
  const next = new Set(stripIds);
  const nextWorking = new Set(working.split(","));
  const fromWorking = new Set(before.working.split(","));
  const oldAttached =
    before.attached !== attached ? slot.querySelector<HTMLElement>(".chat-tab") : null;
  const returnFrom = oldAttached?.getBoundingClientRect();
  let removed = 0;

  function depart(id: string, tab: HTMLElement, bounds: DOMRect | undefined) {
    const kind = nextWorking.has(id) ? "working" : closingIds?.has(id) ? "optimistic" : "removed";
    if (kind === "removed") removed++;
    if (bounds?.width) departures.push({ id, tab, bounds, kind });
  }

  for (const [id, { tab }] of before.positions) {
    if (!next.has(id) && id !== attached) depart(id, tab, visibleBounds(viewport, tab));
    else if (!overflowing && layout !== before.layout) {
      const offset = animations.has(tab) ? parseFloat(getComputedStyle(tab).translate) || 0 : 0;
      lefts.set(id, tab.offsetLeft + offset);
    }
  }
  if (before.attached && oldAttached && !next.has(before.attached))
    depart(before.attached, oldAttached, returnFrom);

  const attaching = attached !== null && before.attached !== attached;
  const dockFrom = attaching
    ? visibleBounds(viewport, before.positions.get(attached)?.tab)?.left
    : undefined;
  const launchFrom =
    attaching && fromWorking.has(attached) ? launcher?.getBoundingClientRect() : undefined;
  return {
    overflowing,
    lefts,
    dockFrom,
    launchFrom,
    returnFrom,
    fromWorking,
    // A remote bulk removal should not replay an entire row of exits.
    departures: removed <= 1 ? departures : departures.filter(({ kind }) => kind !== "removed"),
  };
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
  const previous = useRef<CommittedTabs | null>(null);
  const animations = useRef<Animations>(new Map());
  const previews = useRef(new Map<string, HTMLElement>());
  const selection = useRef<HTMLElement | null>(null);
  const pendingReorder = useRef<Reorder | null>(null);

  function captureReorder(id: string, order: readonly string[]) {
    const element = strip.current;
    if (!enabled || prefersReducedMotion() || !element) return;
    const origin = element.getBoundingClientRect().left - element.scrollLeft;
    const tabs = [...element.querySelectorAll<HTMLElement>(".chat-tab")];
    const held = tabs.find(
      (tab) => tab.dataset.tabId === id && tab.classList.contains("is-dragging"),
    );
    const edgeScale = held ? parseFloat(getComputedStyle(held).scale) || 1 : 1;
    const centers = new Map(
      tabs.map((tab) => {
        const { left, width } = tab.getBoundingClientRect();
        return [tab.dataset.tabId!, left + width / 2 - origin];
      }),
    );
    return () => {
      pendingReorder.current = { id, order, centers, edgeScale };
    };
  }

  const reorder = pendingReorder.current;
  const committed = previous.current;
  const moving = enabled && !dragging && !prefersReducedMotion();
  // Copy only the geometry we need from the old DOM, before Preact reparents or removes it.
  const transition =
    moving &&
    committed?.enabled &&
    strip.current &&
    slot.current &&
    (committed.layout !== layout ||
      committed.working !== working ||
      committed.attached !== attached)
      ? captureTransition(
          committed,
          strip.current,
          slot.current,
          launcher?.current,
          animations.current,
          layout,
          stripIds,
          working,
          attached,
          closingIds,
        )
      : null;

  const cancelMotion = useCallback(() => {
    pendingReorder.current = null;
    for (const tab of animations.current.keys()) cancelAnimation(animations.current, tab);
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
    const running = animations.current;
    const positions = new Map(
      [...element.querySelectorAll<HTMLElement>(".chat-tab")].map((tab) => [
        tab.dataset.tabId!,
        { tab, pinned: tab.classList.contains("is-pinned") },
      ]),
    );
    const before = previous.current;
    previous.current = { layout, working, attached, activeId, enabled, positions };
    if (!dragging && pendingReorder.current === reorder) pendingReorder.current = null;
    for (const tab of running.keys()) if (!tab.isConnected) cancelAnimation(running, tab);
    for (const [id, preview] of previews.current)
      if (id === attached || positions.has(id)) cancelAnimation(running, preview);
    if (!moving || !before?.enabled) return;

    const selected = activeId !== before.activeId ? activeId : null;
    if (activeId !== before.activeId && selection.current)
      cancelAnimation(running, selection.current);
    const ids = [...positions.keys()];
    const local =
      reorder?.order.length === ids.length && ids.every((id, i) => reorder.order[i] === id)
        ? reorder
        : null;
    const oldOrder = [...before.positions.keys()].filter((id) => positions.has(id));
    const newOrder = ids.filter((id) => before.positions.has(id));
    const regrouped = newOrder.filter(
      (id) => before.positions.get(id)?.pinned !== positions.get(id)?.pinned,
    );
    const remote = !local && newOrder.some((id, i) => id !== oldOrder[i]);
    const added = ids.length - newOrder.length;
    const fromWorking = (id: string) => id === before.attached || transition?.fromWorking.has(id);
    const returned = ids.some((id) => !before.positions.has(id) && fromWorking(id));
    // Ordinary insertions (including a rejected close) open their slot immediately.
    const changed =
      remote || regrouped.length || returned || oldOrder.length !== before.positions.size;
    // For a shared reorder, accent the tab that crossed the most slots, not every neighbor.
    let moved: string | undefined;
    if (remote && !regrouped.length) {
      const previousIndices = new Map(oldOrder.map((id, i) => [id, i]));
      let distance = 0;
      newOrder.forEach((id, i) => {
        const change = Math.abs(i - previousIndices.get(id)!);
        if (change > distance) {
          moved = id;
          distance = change;
        }
      });
    }
    const gapDelay = transition?.departures.some(({ kind }) => kind === "optimistic") ? 45 : 0;
    const overflowing = element.scrollWidth > element.clientWidth;
    const attachedTab = destination.querySelector<HTMLElement>(".chat-tab");

    function land(tab: HTMLElement) {
      if (running.has(tab)) return; // In-flight travel already supplies the accent.
      selection.current = tab;
      animate(running, tab, tabLanding(), () => {
        if (selection.current === tab) selection.current = null;
      });
    }

    if (attached && attachedTab) {
      if (before.attached !== attached) {
        const { left } = attachedTab.getBoundingClientRect();
        const launch = transition?.launchFrom;
        const from =
          transition?.dockFrom ?? (launch?.width ? launch.left + launch.width / 2 : undefined);
        cancelAnimation(running, attachedTab);
        if (from !== undefined && Math.abs(from - left) >= 0.5)
          destination.classList.add("is-docking");
        animate(
          running,
          attachedTab,
          tabSettle((from ?? left) - left, {
            accent: true,
            fade: transition?.dockFrom === undefined,
          }),
          () => destination.classList.remove("is-docking"),
        );
      } else if (attached === selected) land(attachedTab);
    }

    // Layout edges are unaffected by transforms; `scrollWidth` can include their overflow.
    const lastTab = positions.get(ids.at(-1) ?? "")?.tab;
    const end = Math.max(
      element.clientWidth,
      lastTab ? lastTab.offsetLeft + lastTab.offsetWidth : 0,
    );
    for (const [id, { tab }] of positions) {
      const left = tab.offsetLeft;
      const right = left + tab.offsetWidth;
      const arranged = local?.id === id || moved === id || regrouped.includes(id);
      const accent = id === selected || arranged;
      const edgeScale = local?.id === id ? local.edgeScale : 1;
      const returning = fromWorking(id);
      const entering = !before.positions.has(id) && (returning || accent || added === 1);
      const center = (left + right) / 2;
      let offset = 0;
      if (entering && returning && !overflowing) {
        const from = id === before.attached ? transition?.returnFrom?.left : undefined;
        offset = from === undefined ? -8 : from - tab.getBoundingClientRect().left;
      } else if (local) offset = (local.centers.get(id) ?? center) - center;
      else if (changed && transition && !overflowing && !transition.overflowing)
        offset = (transition.lefts.get(id) ?? left) - left;
      // Don't let an overshooting tab extend the strip's scroll range.
      offset = Math.min(offset, end - right);
      const bounded = offset < 0 && right - offset >= end;
      if (Math.abs(offset) >= 0.5 || entering || local?.id === id) {
        animate(
          running,
          tab,
          tabSettle(offset, {
            accent: accent || entering,
            reorder: !entering && (!!local || remote || !!regrouped.length),
            edgeScale,
            bounded,
            fade: entering,
            delay: entering || local ? 0 : gapDelay,
          }),
        );
      } else if (accent) land(tab);
    }

    const bar = element.closest<HTMLElement>(".chat-tab-bar");
    if (!bar || !transition?.departures.length) return;
    const origin = bar.getBoundingClientRect();
    const target = launcher?.current?.getBoundingClientRect();
    for (const { id, tab, bounds, kind } of transition.departures) {
      const old = previews.current.get(id);
      if (old) cancelAnimation(running, old);
      const preview = tab.cloneNode(true) as HTMLElement;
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
      // Keep the dead copy out of the tablist and its scrolling content.
      bar.prepend(preview);
      previews.current.set(id, preview);
      const flight =
        kind === "working" && target?.width
          ? target.left + target.width / 2 - (bounds.left + bounds.width / 2)
          : undefined;
      animate(running, preview, tabDeparture(kind === "optimistic", flight), () => {
        previews.current.delete(id);
        preview.remove();
      });
    }
  }, [
    strip,
    slot,
    launcher,
    layout,
    working,
    attached,
    activeId,
    enabled,
    dragging,
    moving,
    reorder,
    transition,
  ]);

  return { cancelMotion, captureReorder };
}
