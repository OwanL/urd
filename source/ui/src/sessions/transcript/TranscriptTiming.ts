// Opt-in marks for attribution in an isolated browser. The stream header mark is
// receipt by JS, not socket arrival. Double rAF bounds a paint opportunity.
export const measureTranscriptTiming =
  typeof location !== "undefined" &&
  new URLSearchParams(location.search).get("transcriptTiming") === "1";

export function markTranscript(phase: string, detail?: unknown): void {
  if (measureTranscriptTiming) performance.mark(`urd:transcript:${phase}`, { detail });
}

export function markTranscriptPaint(): void {
  if (measureTranscriptTiming)
    requestAnimationFrame(() => requestAnimationFrame(() => markTranscript("paint")));
}
