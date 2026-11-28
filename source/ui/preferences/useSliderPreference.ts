import { useCallback, useEffect, useState } from "preact/hooks";
import type { PreferenceKey, PreferencesState } from "./usePreferences.ts";

// Keep completed adjustments queued if Settings closes during a save.
export function useSliderPreference(
  state: PreferencesState,
  preference: PreferenceKey,
  saved: number | null,
  save: (value: number) => Promise<boolean>,
) {
  const { loaded, pending, pendingFor } = state;
  const [selection, setSelection] = useState<{ value: number } | null>(null);
  const [saving, setSaving] = useState(false);
  const commit = useCallback((value: number) => setSelection({ value }), []);
  useEffect(() => {
    if (!loaded || pending || saving || selection === null) return;
    const finish = () => setSelection((latest) => (latest === selection ? null : latest));
    if (selection.value === saved) {
      finish();
      return;
    }
    setSaving(true);
    void save(selection.value).finally(() => {
      finish();
      setSaving(false);
    });
  }, [loaded, pending, save, saved, saving, selection]);

  const error = state.errorFor(preference);
  return {
    value: selection?.value ?? saved,
    disabled: !loaded || (pending && pendingFor !== preference),
    // Working directory already shows errors that apply to all preferences.
    error: selection || error === state.errorFor("workingDirectory") ? null : error,
    commit,
  };
}
