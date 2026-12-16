export type TranscriptScrollDirection = "forward" | "backward";
export type TranscriptRegion = "outside" | "retained" | "near" | "visible";

export const transcriptRetentionMargin = 448;
const symmetricLead = 144;
const forwardLead = 320;

export function transcriptViewportGeometry(
  root: HTMLElement,
  height: number,
): { top: number; bottom: number } | null {
  // A hidden viewport is not evidence that its targets left the retention window.
  if (!height) return null;
  const top = root.getBoundingClientRect().top + root.clientTop;
  return { top, bottom: top + height };
}

export function transcriptTargetGeometry(
  viewport: { top: number; bottom: number },
  target: HTMLElement,
  direction: TranscriptScrollDirection | null,
): { distance: number; height: number; region: TranscriptRegion } {
  const rect = target.getBoundingClientRect();
  const distance = Math.max(viewport.top - rect.bottom, rect.top - viewport.bottom, 0);
  const side = rect.top >= viewport.bottom ? "forward" : "backward";
  const lead = direction === side ? forwardLead : symmetricLead;
  const region =
    distance >= transcriptRetentionMargin
      ? "outside"
      : distance === 0
        ? "visible"
        : distance <= lead
          ? "near"
          : "retained";

  return { distance, height: rect.height, region };
}
