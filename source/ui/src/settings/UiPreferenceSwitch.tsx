import { useId } from "preact/hooks";
import { ErrorRow } from "../controls/ErrorRow.tsx";
import type { UiPreference } from "../preferences/PreferencesClient.ts";
import type { PreferencesState } from "../preferences/usePreferences.ts";
import { SettingsSwitch } from "./SettingsSwitch.tsx";

export function UiPreferenceSwitch({
  state,
  preference,
  label,
}: {
  state: PreferencesState;
  preference: UiPreference;
  label: string;
}) {
  const errorId = useId();
  const pending = state.pendingFor === `ui:${preference}`;
  const loading = !state.loaded && state.loading;
  const error = state.loaded && state.errorFor(`ui:${preference}`);
  const valueLabel = state.loaded ? undefined : state.loading ? "Loading…" : "Unavailable";
  return (
    <div class="ui-preference-setting" aria-busy={pending || loading || undefined}>
      <div class="ui-preference-switch-row">
        <span class="ui-preference-label">{label}</span>
        <SettingsSwitch
          label={label}
          checked={state.loaded && state.ui[preference]}
          valueLabel={valueLabel}
          disabled={!state.loaded || state.pending}
          busy={pending || loading}
          describedBy={error ? errorId : undefined}
          onToggle={() => void state.saveUiPreference(preference, !state.ui[preference])}
        />
      </div>
      {error && (
        <div id={errorId} class="general-settings-feedback">
          <ErrorRow>{error}</ErrorRow>
        </div>
      )}
    </div>
  );
}
