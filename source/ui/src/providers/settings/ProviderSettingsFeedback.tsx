import "./provider-settings-feedback.css";
import { ErrorRow } from "../../controls/ErrorRow.tsx";
import { WarningRow } from "../../controls/WarningRow.tsx";
import type { ProviderConnection } from "../ProviderConnection.ts";
import type { ProviderSettingsState } from "./useProviderSettings.ts";
import { sameProviderConnection } from "./connections/ProviderConnectionRecords.ts";
import { noticeText, operationLabels } from "./ProviderSettingsPresentation.ts";

export function ProviderSettingsFeedback({ state }: { state: ProviderSettingsState }) {
  const conflict = state.notice?.outcome === "conflict" ? state.notice : null;
  const reviewId = conflict?.connectionId ?? state.selectedId;
  const current = reviewId ? state.connections.find((item) => item.id === reviewId) : undefined;
  const reviewed = reviewId ? state.reviewedConnections[reviewId] : undefined;
  const draft = reviewId ? state.drafts[reviewId] : undefined;
  const stale =
    !!current &&
    current.route === "custom" &&
    !!reviewed &&
    !sameProviderConnection(reviewed, current);
  const reviewRequired = !!conflict || stale;
  const notice =
    state.notice && state.notice.outcome !== "conflict" ? noticeText(state.notice) : null;
  const reviewBlocked =
    state.pending !== null ||
    state.confirmation !== null ||
    state.uncertain ||
    state.reading ||
    !!state.errors.connections;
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
      {reviewRequired && (
        <div class="provider-settings-warning" role="status">
          <p>
            {conflict
              ? noticeText(conflict)
              : "Saved settings changed since you reviewed them. Your draft is unchanged."}
          </p>
          {state.reading ? (
            <p>Checking current settings…</p>
          ) : state.errors.connections ? (
            <p>Could not read current settings.</p>
          ) : current && draft ? (
            <>
              <p>
                <strong>Current:</strong> {connectionSummary(current)}
              </p>
              <p>
                <strong>Draft:</strong> {connectionSummary(draft)}
              </p>
              <button
                type="button"
                disabled={reviewBlocked}
                onClick={() => state.actions.reviewConnection(current.id)}
              >
                Use current as base and keep draft
              </button>
            </>
          ) : (
            <p>The provider is no longer available.</p>
          )}
        </div>
      )}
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

function connectionSummary(
  settings: Pick<ProviderConnection, "name" | "endpoint" | "api" | "authentication">,
): string {
  const api =
    settings.api === "openAIResponses"
      ? "Responses"
      : settings.api === "openAIChatCompletions"
        ? "Chat Completions"
        : "Anthropic Messages";
  const authentication =
    settings.authentication === "none"
      ? "No authentication"
      : settings.authentication === "apiKey"
        ? "API key"
        : "OAuth";
  return `${settings.name} · ${settings.endpoint} · ${api} · ${authentication}`;
}
