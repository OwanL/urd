/** Shared motion helpers for the close and switch studies. */

import { springEasing } from "../../src/controls/SpringEasing.ts";

export const easing = {
  out: "cubic-bezier(0.2, 0.7, 0.3, 1)",
  in: "cubic-bezier(0.5, 0, 0.8, 0.4)",
  inOut: "cubic-bezier(0.6, 0, 0.3, 1)",
  springy: springEasing(0.5),
  // Tabs travel further than decorations, so they overshoot less.
  gap: springEasing(0.72),
  settle: springEasing(0.75),
};

export function decoration(parent: HTMLElement, className: string, markup = ""): HTMLElement {
  const element = document.createElement("span");
  element.className = className;
  element.innerHTML = markup;
  parent.append(element);
  return element;
}

/** A layer decoration centred on a point. */
export function pointAt(layer: HTMLElement, className: string, x: number, y: number, markup = "") {
  const element = decoration(layer, className, markup);
  Object.assign(element.style, { left: `${x}px`, top: `${y}px` });
  return element;
}

export const centre = (rect: DOMRect) =>
  [rect.left + rect.width / 2, rect.top + rect.height / 2] as const;
export const check =
  '<svg viewBox="0 0 16 16" aria-hidden="true"><path d="M3.5 8.5l3 3 6-7" pathLength="1"/></svg>';

/** Resolves once every animation under `root` has finished or been cancelled. */
export async function settled(root: Element): Promise<void> {
  await Promise.allSettled(root.getAnimations({ subtree: true }).map(({ finished }) => finished));
}

let audio: AudioContext | null = null;

/** A short, quiet two-note chime, synthesised so the preview has no audio assets. */
export function chime(): void {
  audio ??= new AudioContext();
  const start = audio.currentTime + 0.01;
  for (const [offset, frequency] of [
    [0, 1318.5],
    [0.07, 1975.5],
  ] as const) {
    const tone = audio.createOscillator();
    const level = audio.createGain();
    tone.type = "sine";
    tone.frequency.value = frequency;
    level.gain.setValueAtTime(0, start + offset);
    level.gain.linearRampToValueAtTime(0.035, start + offset + 0.008);
    level.gain.exponentialRampToValueAtTime(0.0001, start + offset + 0.32);
    tone.connect(level).connect(audio.destination);
    tone.start(start + offset);
    tone.stop(start + offset + 0.34);
  }
}
