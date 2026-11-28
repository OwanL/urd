import { useCallback } from "preact/hooks";
import { defaultCompactionTriggerTokenCount } from "./CompactionTrigger.ts";
import type { PreferencesState } from "./usePreferences.ts";
import { useSliderPreference } from "./useSliderPreference.ts";

export function useCompactionTrigger(state: PreferencesState) {
  const saved =
    state.preferences?.compactionTriggerTokenCount ?? defaultCompactionTriggerTokenCount;
  const { saveCompactionTriggerTokenCount } = state;
  const save = useCallback(
    (tokens: number) =>
      saveCompactionTriggerTokenCount(
        tokens === defaultCompactionTriggerTokenCount ? null : tokens,
      ),
    [saveCompactionTriggerTokenCount],
  );
  const { value, ...controls } = useSliderPreference(
    state,
    "compactionTriggerTokenCount",
    saved,
    save,
  );
  return { tokens: value ?? saved, ...controls };
}

export type CompactionTrigger = ReturnType<typeof useCompactionTrigger>;
