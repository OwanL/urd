import { useLayoutEffect } from "preact/hooks";

const systemQuery = "(prefers-reduced-motion: reduce)";
const reducedMotionAttribute = "data-reduced-motion";
let alwaysAnimate = false;

export function applyMotionPreference(enabled: boolean) {
  alwaysAnimate = enabled;
  document.documentElement.toggleAttribute(
    reducedMotionAttribute,
    !enabled && window.matchMedia(systemQuery).matches,
  );
}

export function startMotionPreference() {
  applyMotionPreference(alwaysAnimate);
  window
    .matchMedia(systemQuery)
    .addEventListener("change", () => applyMotionPreference(alwaysAnimate));
}

export function useMotionPreference(enabled: boolean) {
  useLayoutEffect(() => applyMotionPreference(enabled), [enabled]);
}

export function prefersReducedMotion(): boolean {
  return document.documentElement.hasAttribute(reducedMotionAttribute);
}
