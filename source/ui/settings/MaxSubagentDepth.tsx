import { useId, useRef, useState } from "preact/hooks";
import { parseSubagentDepthInput } from "../preferences/SubagentDepthInput.ts";
import type { PreferencesState } from "../preferences/usePreferences.ts";

const depthDescription = "0 disables delegation. The main agent is not counted.";

export function MaxSubagentDepth({ state }: { state: PreferencesState }) {
  const id = useId();
  const saved = state.preferences?.maxSubagentDepth;
  const [draft, setDraft] = useState<{ value: string; base: number } | null>(null);
  const draftRef = useRef(draft);
  const [validation, setValidation] = useState<string | null>(null);
  const [saving, setSaving] = useState(false);
  const savingRef = useRef(false);
  const value = draft?.value ?? (saved === undefined ? "" : String(saved));
  const stale = draft !== null && saved !== draft.base && !saving;
  const error = state.loaded ? state.errorFor("maxSubagentDepth") : null;
  const blocked = saved === undefined || state.pending || saving;

  const updateDraft = (next: typeof draft) => {
    draftRef.current = next;
    setDraft(next);
  };

  const save = async () => {
    const current = draftRef.current;
    if (blocked || savingRef.current || !current || current.base !== saved) return;
    const depth = parseSubagentDepthInput(current.value);
    if (depth === null) {
      setValidation("Enter a whole number from 0 to 2,147,483,647.");
      return;
    }
    if (depth === saved) {
      updateDraft(null);
      setValidation(null);
      return;
    }
    setValidation(null);
    savingRef.current = true;
    setSaving(true);
    if (await state.saveMaxSubagentDepth(depth)) updateDraft(null);
    savingRef.current = false;
    setSaving(false);
  };

  return (
    <form
      class="general-setting-form"
      aria-busy={saving}
      onSubmit={(event) => {
        event.preventDefault();
        void save();
      }}
    >
      <label htmlFor={id}>Max subagent depth</label>
      <div class="settings-number-control">
        <input
          id={id}
          type="text"
          inputMode="numeric"
          autoComplete="off"
          value={value}
          title={depthDescription}
          aria-description={depthDescription}
          aria-describedby={validation ? `${id}-error` : undefined}
          aria-invalid={validation ? "true" : undefined}
          disabled={saved === undefined}
          readOnly={blocked}
          onInput={(event) => {
            if (saved === undefined) return;
            const next = event.currentTarget.value;
            updateDraft(
              next === String(saved)
                ? null
                : { value: next, base: draftRef.current?.base ?? saved },
            );
            setValidation(null);
            state.clearError();
          }}
          onBlur={() => void save()}
          onKeyDown={(event) => {
            if (event.key !== "Escape" || !draftRef.current || savingRef.current) return;
            event.preventDefault();
            updateDraft(null);
            setValidation(null);
            state.clearError();
          }}
        />
        {stale && (
          <button
            type="button"
            onClick={() => {
              updateDraft(null);
              setValidation(null);
            }}
          >
            Use saved value
          </button>
        )}
      </div>
      <div class="general-settings-feedback" aria-live="polite">
        {stale && <p>Saved depth changed. Use the saved value before editing again.</p>}
        {validation && (
          <p id={`${id}-error`} role="alert">
            {validation}
          </p>
        )}
        {error && <p role="alert">{error}</p>}
      </div>
    </form>
  );
}
