import { springEasing } from "../../../controls/SpringEasing.ts";
import { prefersReducedMotion } from "../../../preferences/MotionPreference.ts";
import "./motion.css";

type Study = "impact" | "rubber" | "current";

// This is a visual layer only: the Workspace still owns all drag and drop behavior.
export function installMotionStudies() {
  let study: Study = "impact";
  const panel = document.createElement("fieldset");
  panel.className = "motion-studies";
  panel.innerHTML = `<legend>Drag study</legend><label><input type="radio" name="study" value="impact" checked> Impact</label><label><input type="radio" name="study" value="rubber"> Rubber rail</label><label><input type="radio" name="study" value="current"> Current</label>`;
  document.body.prepend(panel);
  const layer = document.createElement("div");
  layer.className = "study-layer";
  layer.setAttribute("aria-hidden", "true");
  document.body.append(layer);
  const animations = new Set<Animation>();
  const neighborMotion = new Map<HTMLElement, Animation>();
  let rail: HTMLElement | null = null;
  let pointer: number | null = null;
  function stopNeighbors() {
    for (const animation of neighborMotion.values()) animation.cancel();
    neighborMotion.clear();
  }
  function clear() {
    stopNeighbors();
    for (const animation of animations) animation.cancel();
    animations.clear();
    layer.replaceChildren();
    rail = null;
  }
  panel.addEventListener("change", (event) => {
    study = (event.target as HTMLInputElement).value as Study;
    document.documentElement.dataset.tabStudy = study;
    clear();
  });
  document.documentElement.dataset.tabStudy = study;
  const spring = springEasing(0.48);
  function echo(tab: HTMLElement, frames: Keyframe[], duration: number) {
    const strip = tab.closest<HTMLElement>(".chat-tabs");
    if (!strip || prefersReducedMotion() || study === "current") return;
    const bounds = tab.getBoundingClientRect();
    const viewport = strip.getBoundingClientRect();
    const clip = document.createElement("div");
    clip.className = "study-clip";
    Object.assign(clip.style, {
      left: `${viewport.left}px`,
      top: `${viewport.top}px`,
      width: `${viewport.width}px`,
      height: `${viewport.height}px`,
    });
    // A title-less surface accent avoids duplicating controls or readable tab labels.
    const copy = document.createElement("div");
    copy.className = `study-echo ${study === "impact" ? "impact-echo" : "rubber-echo"}`;
    Object.assign(copy.style, {
      left: `${bounds.left - viewport.left}px`,
      top: `${bounds.top - viewport.top}px`,
      width: `${bounds.width}px`,
      height: `${bounds.height}px`,
    });
    clip.append(copy);
    layer.append(clip);
    const animation = copy.animate(frames, { duration, easing: spring });
    animations.add(animation);
    animation.onfinish = animation.oncancel = () => {
      animations.delete(animation);
      clip.remove();
    };
  }
  // The rail is a separate decoration; it never participates in scrolling.
  function releaseRail() {
    const released = rail;
    rail = null;
    if (!released) return;
    const animation = released.animate(
      [
        { transform: released.style.transform, opacity: 1 },
        { transform: "scaleX(1)", opacity: 0.95, offset: 0.38 },
        { transform: "scaleX(.92)", opacity: 0.65, offset: 0.63 },
        { transform: "scaleX(1)", opacity: 0 },
      ],
      { duration: 500, easing: spring },
    );
    animations.add(animation);
    animation.onfinish = animation.oncancel = () => {
      animations.delete(animation);
      released.remove();
    };
  }
  window.addEventListener(
    "pointermove",
    (event) => {
      if (event.pointerId !== pointer || study !== "rubber" || prefersReducedMotion()) return;
      const strip = document.querySelector<HTMLElement>(".chat-tabs.is-reordering");
      if (!strip) return;
      const bounds = strip.getBoundingClientRect();
      const pull = Math.max(
        -1,
        Math.min(1, (event.clientX - (bounds.left + bounds.width / 2)) / (bounds.width / 2)),
      );
      if (!rail || !rail.isConnected) {
        rail = document.createElement("div");
        rail.className = "study-rail";
        layer.append(rail);
      }
      Object.assign(rail.style, {
        left: `${bounds.left}px`,
        top: `${bounds.bottom - 7}px`,
        width: `${bounds.width}px`,
        transformOrigin: pull < 0 ? "left center" : "right center",
        transform: `scaleX(${1 - Math.abs(pull) * 0.23})`,
      });
    },
    true,
  );
  new MutationObserver(() => {
    if (prefersReducedMotion()) clear();
  }).observe(document.documentElement, { attributeFilter: ["data-reduced-motion"] });
  function give(tab: HTMLElement, depth: number, rebound: number, duration: number) {
    neighborMotion.get(tab)?.cancel();
    const animation = tab.animate(
      [
        { scale: "1 1" },
        { scale: `1 ${depth}`, offset: 0.2 },
        { scale: `1 ${rebound}`, offset: 0.55 },
        { scale: "1 1" },
      ],
      { duration, easing: "ease-out" },
    );
    neighborMotion.set(tab, animation);
    animation.onfinish = animation.oncancel = () => {
      if (neighborMotion.get(tab) === animation) neighborMotion.delete(tab);
    };
  }
  function cancelDrag() {
    pointer = null;
    observer.disconnect();
    clear();
  }
  window.addEventListener(
    "keydown",
    (event) => {
      if (event.key === "Escape") cancelDrag();
    },
    true,
  );
  window.addEventListener("blur", cancelDrag);
  window.addEventListener(
    "pointercancel",
    (event) => {
      if (event.pointerId === pointer) cancelDrag();
    },
    true,
  );
  const positions = new WeakMap<HTMLElement, string>();
  const observer = new MutationObserver((records) => {
    if (prefersReducedMotion() || study === "current") return;
    if (rail && !document.querySelector(".chat-tabs.is-reordering")) cancelDrag();
    const changed = new Set<HTMLElement>();
    for (const record of records) {
      const tab = record.target;
      if (
        !(tab instanceof HTMLElement) ||
        !tab.matches(".chat-tabs.is-reordering .chat-tab:not(.is-dragging)")
      )
        continue;
      const position = `${tab.style.transform}|${tab.style.translate}`;
      if (positions.get(tab) !== position) {
        if (positions.has(tab)) changed.add(tab);
        positions.set(tab, position);
      }
    }
    if (study === "impact") {
      for (const tab of changed) {
        give(tab, 0.62, 1.13, 180);
        const direction = Math.sign(Number.parseFloat(tab.style.translate) || 1);
        echo(
          tab,
          [
            { transform: `translateX(${-direction * 28}px) scale(.68, 1.2)`, opacity: 1 },
            {
              transform: `translateX(${direction * 11}px) scale(1.1, .9)`,
              opacity: 0.9,
              offset: 0.55,
            },
            { transform: "none", opacity: 0 },
          ],
          380,
        );
      }
    } else if (study === "rubber" && changed.size) {
      const strip = [...changed][0]!.closest<HTMLElement>(".chat-tabs")!;
      for (const [index, tab] of [
        ...strip.querySelectorAll<HTMLElement>(".chat-tab:not(.is-dragging)"),
      ].entries()) {
        give(tab, 0.82, 1.08, 280);
        echo(
          tab,
          [
            { transform: `translateX(${index % 2 ? -26 : 26}px) scale(.83, 1.12)`, opacity: 0.9 },
            { transform: "none", opacity: 0 },
          ],
          550,
        );
      }
    }
  });
  // Observe only this strip, and only during the gesture.
  window.addEventListener(
    "pointerdown",
    (event) => {
      if (!event.isPrimary || event.pointerType === "touch" || event.button !== 0) return;
      const strip = (event.target as Element)
        .closest('.chat-tabs [role="tab"]')
        ?.closest(".chat-tabs");
      if (!strip) return;
      cancelDrag();
      pointer = event.pointerId;
      for (const sibling of strip.querySelectorAll<HTMLElement>(".chat-tab"))
        positions.set(sibling, `${sibling.style.transform}|${sibling.style.translate}`);
      observer.observe(strip, { subtree: true, attributeFilter: ["style", "class"] });
    },
    true,
  );
  window.addEventListener(
    "pointerup",
    (event) => {
      if (event.pointerId !== pointer) return;
      const held = document.querySelector<HTMLElement>(".chat-tabs.is-reordering .is-dragging");
      const bounds = held?.closest(".chat-tabs")?.getBoundingClientRect();
      if (
        !held ||
        !bounds ||
        event.clientX < bounds.left ||
        event.clientX > bounds.right ||
        event.clientY < bounds.top ||
        event.clientY > bounds.bottom
      ) {
        cancelDrag();
        return;
      }
      pointer = null;
      observer.disconnect();
      stopNeighbors();
      releaseRail();
      const impact = study === "impact";
      echo(
        held,
        [
          { transform: impact ? "scale(1.09, .61)" : "scale(1.03, .72)", opacity: 1 },
          {
            transform: impact ? "scale(.91, 1.18)" : "scale(.94, 1.12)",
            opacity: 0.85,
            offset: 0.48,
          },
          { transform: "none", opacity: 0 },
        ],
        impact ? 300 : 480,
      );
    },
    true,
  );
}
