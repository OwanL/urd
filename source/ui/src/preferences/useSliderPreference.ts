import { useCallback, useEffect, useState } from "preact/hooks";
import type { PreferenceKey, PreferencesState } from "./usePreferences.ts";

// Keep completed adjustments queued if Settings closes during a save.
export function useSliderPreference<T extends number | null>(
  state: PreferencesState,
  preference: PreferenceKey,
  saved: T | undefined,
  save: (value: T, expected: T) => Promise<boolean>,
  toStored: (value: number) => T,
) {
  const { loaded, pending, pendingFor } = state;
  type Selection = { value: T; expected: T };
  const [selection, setSelection] = useState<Selection | null>(null);
  const [saving, setSaving] = useState<Selection | null>(null);
  const commit = useCallback(
    (value: number) => {
      // A queued adjustment follows our own write, never a peer's intervening edit.
      const expected = saving ? saving.value : saved;
      if (expected !== undefined) setSelection({ value: toStored(value), expected });
    },
    [saved, saving, toStored],
  );
  useEffect(() => {
    if (!loaded || pending || saving || selection === null) return;
    if (selection.value === selection.expected) {
      setSelection(null);
      return;
    }
    setSaving(selection);
    void save(selection.value, selection.expected).then((success) => {
      setSelection((latest) => (success && latest !== selection ? latest : null));
      setSaving(null);
    });
  }, [loaded, pending, save, saving, selection]);

  const error = state.errorFor(preference);
  return {
    value: selection ? selection.value : (saved ?? null),
    disabled: !loaded || (pending && pendingFor !== preference),
    // Working directory already shows errors that apply to all preferences.
    error: selection || error === state.errorFor("workingDirectory") ? null : error,
    commit,
  };
}
