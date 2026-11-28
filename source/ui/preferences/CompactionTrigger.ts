// Matches the server's ContextTokenBudget default. Selecting it saves null.
export const defaultCompactionTriggerTokenCount = 150_000;
export const compactionSlider = { min: 40_000, max: 300_000, step: 5_000 } as const;

// Previously saved overrides can fall outside the slider or between steps.
export function compactionSliderPosition(tokenCount: number): number {
  const { min, max, step } = compactionSlider;
  return Math.min(max, Math.max(min, Math.round(tokenCount / step) * step));
}
