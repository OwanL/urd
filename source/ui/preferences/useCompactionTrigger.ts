import { useCallback, useEffect, useState } from "preact/hooks";
import { defaultCompactionTriggerTokenCount } from "./CompactionTrigger.ts";
import type { PreferencesState } from "./usePreferences.ts";

const preference = "compactionTriggerTokenCount";

// Keep completed adjustments queued even if the user closes Settings during a save.
export function useCompactionTrigger(state: PreferencesState) {
  const saved =
    state.preferences?.compactionTriggerTokenCount ?? defaultCompactionTriggerTokenCount;
  const { loaded, pending, pendingFor, saveCompactionTriggerTokenCount: save } = state;
  const [selection, setSelection] = useState<{ tokens: number } | null>(null);
  const [saving, setSaving] = useState(false);
  const commit = useCallback((tokens: number) => setSelection({ tokens }), []);
  useEffect(() => {
    if (!loaded || pending || saving || selection === null) return;
    const finish = () => setSelection((latest) => (latest === selection ? null : latest));
    const { tokens } = selection;
    if (tokens === saved) {
      finish();
      return;
    }
    setSaving(true);
    void save(tokens === defaultCompactionTriggerTokenCount ? null : tokens).finally(() => {
      finish();
      setSaving(false);
    });
  }, [loaded, pending, save, saved, saving, selection]);

  const error = state.errorFor(preference);
  return {
    tokens: selection?.tokens ?? saved,
    disabled: !loaded || (pending && pendingFor !== preference),
    // Working directory already shows errors that apply to all preferences.
    error: selection || error === state.errorFor("workingDirectory") ? null : error,
    commit,
  };
}

export type CompactionTrigger = ReturnType<typeof useCompactionTrigger>;
