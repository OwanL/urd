import type { ProviderConnection } from "../../ProviderConnection.ts";
import type { ProviderSettingsState } from "../useProviderSettings.ts";
import { isOpenCodeGo } from "../../OpenCodeGo.ts";

export function ProviderApiKeyForm({
  state,
  connection,
  disabled,
  inSetup = false,
}: {
  state: ProviderSettingsState;
  connection: ProviderConnection;
  disabled: boolean;
  inSetup?: boolean;
}) {
  return (
    <form
      onSubmit={(event) => {
        event.preventDefault();
        void state.actions.replaceApiKey(connection, inSetup);
      }}
    >
      <fieldset disabled={disabled}>
        <label class="provider-settings-field">
          API key
          <input
            type="password"
            value={state.apiKey}
            autoComplete="new-password"
            spellcheck={false}
            autoCapitalize="off"
            onInput={(event) => state.actions.setApiKey(event.currentTarget.value)}
          />
        </label>
        {isOpenCodeGo(connection) && (
          <p class="provider-settings-secondary">
            <a href="https://opencode.ai/console" target="_blank" rel="noopener noreferrer">
              Create a personal key in OpenCode Console ↗
            </a>
          </p>
        )}
        <button type="submit" disabled={!state.apiKey}>
          Save key
        </button>
        {state.notice?.operation === "replaceApiKey" && state.notice.outcome === "succeeded" && (
          <p role="status">Key saved.</p>
        )}
      </fieldset>
    </form>
  );
}
