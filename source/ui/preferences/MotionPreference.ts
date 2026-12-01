import { useEffect, useState } from "preact/hooks";

const storageKey = "urd.always-animate.v1";
const systemQuery = "(prefers-reduced-motion: reduce)";
const reducedMotionAttribute = "data-reduced-motion";
const changes = new EventTarget();
let alwaysAnimate = false;

function applyPreference(enabled: boolean) {
  document.documentElement.toggleAttribute(
    reducedMotionAttribute,
    !enabled && window.matchMedia(systemQuery).matches,
  );
  if (enabled === alwaysAnimate) return;
  alwaysAnimate = enabled;
  changes.dispatchEvent(new Event("change"));
}

function syncStoredPreference() {
  let enabled = false;
  try {
    enabled = window.localStorage.getItem(storageKey) === "on";
  } catch {
    // Follow the system preference if storage is unavailable on startup.
  }
  applyPreference(enabled);
}

export function startMotionPreference() {
  syncStoredPreference();
  window.matchMedia(systemQuery).addEventListener("change", () => applyPreference(alwaysAnimate));
  window.addEventListener("storage", (event) => {
    if (
      (event.key === storageKey || event.key === null) &&
      event.storageArea === window.localStorage
    )
      syncStoredPreference();
  });
}

export function prefersReducedMotion(): boolean {
  return document.documentElement.hasAttribute(reducedMotionAttribute);
}

export function useAlwaysAnimate(): boolean {
  const [enabled, setEnabled] = useState(alwaysAnimate);
  useEffect(() => {
    const sync = () => setEnabled(alwaysAnimate);
    changes.addEventListener("change", sync);
    sync();
    return () => changes.removeEventListener("change", sync);
  }, []);
  return enabled;
}

export function setAlwaysAnimate(enabled: boolean) {
  applyPreference(enabled);
  try {
    if (enabled) window.localStorage.setItem(storageKey, "on");
    else window.localStorage.removeItem(storageKey);
  } catch {
    // Apply in this page even if the browser cannot save the preference.
  }
}
