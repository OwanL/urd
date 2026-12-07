/** Shared motion helpers for the close and switch studies. */

/**
 * A damped spring as a CSS `linear()` easing that settles within the animation's duration.
 * `damping` is the damping ratio: lower values overshoot more.
 */
export function springEasing(damping: number, samples = 40): string {
  const decay = Math.log(1000); // The envelope reaches 0.1% at the end of the duration.
  const omega = decay / damping;
  const damped = omega * Math.sqrt(1 - damping * damping);
  const points = Array.from({ length: samples + 1 }, (_, index) => {
    const t = index / samples;
    const value =
      1 -
      Math.exp(-decay * t) *
        (Math.cos(damped * t) + ((damping * omega) / damped) * Math.sin(damped * t));
    return index === samples ? 1 : Math.round(value * 1000) / 1000;
  });
  return `linear(${points.join(", ")})`;
}

export const easing = {
  out: "cubic-bezier(0.2, 0.7, 0.3, 1)",
  in: "cubic-bezier(0.5, 0, 0.8, 0.4)",
  inOut: "cubic-bezier(0.6, 0, 0.3, 1)",
  springy: springEasing(0.5),
  // Tabs travel further than decorations, so they overshoot less.
  gap: springEasing(0.72),
  settle: springEasing(0.75),
};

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
