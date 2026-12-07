import "./provider-settings-feedback.css";
import { ErrorRow } from "../../controls/ErrorRow.tsx";
import { WarningRow } from "../../controls/WarningRow.tsx";
import type { ProviderSettingsState } from "./useProviderSettings.ts";
import { noticeText, operationLabels } from "./ProviderSettingsPresentation.ts";

export function ProviderSettingsFeedback({ state }: { state: ProviderSettingsState }) {
  const notice = state.notice ? noticeText(state.notice) : null;
  return (
    <div class="provider-settings-feedback">
      {state.pending && <p role="status">{operationLabels[state.pending]}…</p>}
      {notice &&
        (state.notice?.outcome === "uncertain" ? (
          <div role="status">
            <WarningRow>{notice}</WarningRow>
          </div>
        ) : state.notice?.outcome === "rejected" ? (
          <ErrorRow>{notice}</ErrorRow>
        ) : (
          <p role="status">{notice}</p>
        ))}
      {state.uncertain && state.connectionsReloadedAfterUncertainty && (
        <div class="provider-settings-warning" role="status">
          <p>Review the saved connections and status. Another add may create a duplicate.</p>
          <button type="button" onClick={() => state.actions.allowNewCommands()}>
            I reviewed the state — allow new commands
          </button>
        </div>
      )}
      {state.errors.connections && <ErrorRow>{state.errors.connections}</ErrorRow>}
    </div>
  );
}
