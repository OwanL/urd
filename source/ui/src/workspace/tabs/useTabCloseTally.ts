import type { RefObject } from "preact";
import { useCallback, useLayoutEffect, useRef } from "preact/hooks";
import { springEasing } from "../../controls/SpringEasing.ts";
import { prefersReducedMotion } from "../../preferences/MotionPreference.ts";
import type { CloseTally } from "../../sessions/SessionClient.ts";
import { readVisibleTab } from "./TabVisibility.ts";
import "./tab-close-tally.css";

type CloseOrigin = { x: number; y: number; anchorLeft: number; anchorTop: number };
type CloseGesture = { started: number; origin: CloseOrigin | null };
const easeOut = "cubic-bezier(0.2, 0.7, 0.3, 1)";
const spring = springEasing(0.5);
const check = '<svg viewBox="0 0 16 16"><path d="M3.5 8.5l3 3 6-7" pathLength="1"/></svg>';

/** The press may be optimistic, but the counter and its dot belong to the server receipt. */
export function useTabCloseTally(anchor: RefObject<HTMLButtonElement | null>) {
  const current = useRef<(() => void) | null>(null);
  const lastReceipt = useRef<CloseTally | null>(null);
  const slot = useRef<HTMLDivElement>(null);
  // Discard an animation positioned for the old layout, not its receipt history.
  const compactSlot = useCallback((element: HTMLDivElement | null) => {
    current.current?.();
    slot.current = element;
  }, []);
  useLayoutEffect(() => {
    const observer = new MutationObserver(() => {
      if (prefersReducedMotion()) current.current?.();
    });
    observer.observe(document.documentElement, { attributeFilter: ["data-reduced-motion"] });
    return () => {
      observer.disconnect();
      current.current?.();
    };
  }, []);

  function capture(control: Element | null): CloseGesture {
    return { started: performance.now(), origin: captureOrigin(control) };
  }

  function captureOrigin(control: Element | null): CloseOrigin | null {
    if (!control || prefersReducedMotion()) return null;
    const tab = readVisibleTab(control.closest("[data-tab-id]"));
    const button = anchor.current?.getBoundingClientRect();
    if (!tab || !button) return null;
    const { left, right } = tab.clip ?? tab.bounds;
    return {
      x: (left + right) / 2,
      y: tab.bounds.top + tab.bounds.height / 2,
      anchorLeft: button.left,
      anchorTop: button.top,
    };
  }

  function confirm(receipt: CloseTally, { origin, started }: CloseGesture): boolean {
    const last = lastReceipt.current;
    // Responses can arrive out of order, including across host-local midnight.
    if (
      last &&
      (receipt.day < last.day || (receipt.day === last.day && receipt.count <= last.count))
    )
      return false;
    lastReceipt.current = receipt;
    const anchorBounds = anchor.current?.getBoundingClientRect();
    if (!anchorBounds?.width || document.hidden) return false;
    current.current?.();
    const reduced = prefersReducedMotion();
    const elapsed = performance.now() - started;
    // Keep the gesture's launch point across slow receipts, unless the header moved.
    const fly =
      !reduced &&
      !slot.current &&
      origin &&
      Math.abs(anchorBounds.left - origin.anchorLeft) < 2 &&
      Math.abs(anchorBounds.top - origin.anchorTop) < 2;
    const delay = fly ? Math.max(0, 110 - elapsed) : 0;
    const arrival = fly ? delay + 310 : 0;
    const layer = document.createElement("div");
    layer.className = "tab-close-tally";
    layer.setAttribute("aria-hidden", "true");
    const chip = document.createElement("span");
    chip.className = "tally-chip";
    chip.innerHTML = `${check}<span class="tally-number"><span>${receipt.count}</span></span>`;
    const label = document.createElement("span");
    label.className = "tally-label";
    label.textContent = "closed today";
    chip.append(label);
    layer.append(chip);
    // Let the phone header lay the receipt out between the title and its actions.
    if (slot.current) slot.current.append(layer);
    else {
      document.body.append(layer);
      Object.assign(chip.style, {
        left: `${Math.max(8, anchorBounds.left - chip.offsetWidth - 8)}px`,
        top: `${anchorBounds.top + (anchorBounds.height - chip.offsetHeight) / 2}px`,
      });
    }

    let timeout: number | undefined;
    function remove() {
      window.clearTimeout(timeout);
      for (const animation of layer.getAnimations({ subtree: true })) animation.cancel();
      layer.remove();
      if (current.current === remove) current.current = null;
    }
    current.current = remove;
    if (reduced) {
      timeout = window.setTimeout(remove, 2200);
      return true;
    }
    const number = chip.querySelector(".tally-number")!;
    const digit = number.firstElementChild!;
    if (fly) {
      const previous = document.createElement("span");
      previous.textContent = String(receipt.count - 1);
      number.prepend(previous);
      previous.animate(
        { transform: ["none", "translateY(-100%)"], opacity: [1, 0] },
        { delay: arrival, duration: 230, easing: easeOut, fill: "both" },
      );
      digit.animate(
        { transform: ["translateY(100%)", "none"], opacity: [0, 1] },
        { delay: arrival, duration: 230, easing: easeOut, fill: "both" },
      );
      launchDot(layer, chip, origin, delay, arrival - delay);
    }
    chip.animate(
      [
        { opacity: 0, offset: 0 },
        { opacity: 1, offset: 0.08 },
        { opacity: 1, offset: 0.87 },
        { opacity: 0, offset: 1 },
      ],
      { duration: 2500 },
    ).onfinish = remove;
    chip.animate(
      [
        { transform: "none", easing: easeOut },
        { offset: 0.2, transform: "translateY(2px) scale(1.05, 0.88)", easing: spring },
        { transform: "none" },
      ],
      { delay: arrival, duration: 320 },
    );
    chip
      .querySelector("path")!
      .animate(
        { strokeDashoffset: [1, 0] },
        { delay: arrival, duration: 200, easing: easeOut, fill: "both" },
      );
    return true;
  }

  return { capture, confirm, compactSlot };
}

function launchDot(
  layer: HTMLElement,
  chip: HTMLElement,
  from: CloseOrigin,
  delay: number,
  duration: number,
) {
  const target = chip.querySelector("svg")!.getBoundingClientRect();
  const dx = target.left + target.width / 2 - from.x;
  const dy = target.top + target.height / 2 - from.y;
  const dot = document.createElement("span");
  dot.className = "tally-dot";
  Object.assign(dot.style, { left: `${from.x}px`, top: `${from.y}px` });
  layer.append(dot);
  const at = (x: number, y: number, scale: number) =>
    `translate(calc(-50% + ${x}px), calc(-50% + ${y}px)) scale(${scale})`;
  dot.animate(
    [
      { transform: at(0, 3, 0.4), opacity: 0 },
      { offset: 0.12, transform: at(0, 4, 1.08), opacity: 1 },
      { offset: 0.55, transform: at(dx * 0.5, dy * 0.5 + 13, 1), opacity: 1 },
      { offset: 0.94, transform: at(dx, dy, 0.7), opacity: 1 },
      { transform: at(dx, dy, 0.4), opacity: 0 },
    ],
    { delay, duration, fill: "both" },
  );
}
