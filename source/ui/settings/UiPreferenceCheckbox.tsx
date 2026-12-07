import { ErrorRow } from "../controls/ErrorRow.tsx";
import type { UiPreference } from "../preferences/PreferencesClient.ts";
import type { PreferencesState } from "../preferences/usePreferences.ts";

export function UiPreferenceCheckbox({
  state,
  preference,
  label,
}: {
  state: PreferencesState;
  preference: UiPreference;
  label: string;
}) {
  const error = state.loaded && state.errorFor(`ui:${preference}`);
  return (
    <div>
      <label class="general-settings-checkbox">
        <input
          type="checkbox"
          checked={state.ui[preference]}
          disabled={!state.loaded || state.pending}
          onChange={(event) => void state.saveUiPreference(preference, event.currentTarget.checked)}
        />
        {label}
      </label>
      {error && (
        <div class="general-settings-feedback">
          <ErrorRow>{error}</ErrorRow>
        </div>
      )}
    </div>
  );
}
