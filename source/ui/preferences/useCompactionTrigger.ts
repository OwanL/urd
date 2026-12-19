import { defaultCompactionTriggerTokenCount } from "./CompactionTrigger.ts";
import type { PreferencesState } from "./usePreferences.ts";
import { useSliderPreference } from "./useSliderPreference.ts";

export function useCompactionTrigger(state: PreferencesState) {
  const { value, ...controls } = useSliderPreference(
    state,
    "compactionTriggerTokenCount",
    state.preferences?.compactionTriggerTokenCount,
    state.saveCompactionTriggerTokenCount,
    (tokens) => (tokens === defaultCompactionTriggerTokenCount ? null : tokens),
  );
  return { tokens: value ?? defaultCompactionTriggerTokenCount, ...controls };
}

export type CompactionTrigger = ReturnType<typeof useCompactionTrigger>;
