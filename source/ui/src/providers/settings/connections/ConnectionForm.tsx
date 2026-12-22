import "./connection-form.css";
import { useId } from "preact/hooks";
import type { ProviderConnection } from "../../ProviderConnection.ts";
import type { ConnectionBindingDraft } from "../ProviderSettingsTypes.ts";
import type { ProviderSettingsState } from "../useProviderSettings.ts";
import { providerLabel } from "../../ProviderLabel.ts";

export function ConnectionForm({
  state,
  connection,
  disabled,
  submitDisabled = false,
  withoutCredentials = false,
  onCreate,
}: {
  state: ProviderSettingsState;
  connection?: ProviderConnection;
  disabled: boolean;
  submitDisabled?: boolean;
  withoutCredentials?: boolean;
  onCreate?: () => void;
}) {
  const id = useId();
  const { actions } = state;
  const draft = connection ? state.drafts[connection.id] : state.add;
  if (!draft) return null;
  const edit = (update: Partial<ConnectionBindingDraft>) =>
    connection ? actions.edit(connection.id, update) : actions.editAdd(update);

  return (
    <form
      onSubmit={(event) => {
        event.preventDefault();
        if (disabled || submitDisabled) return;
        if (connection) void actions.save(connection);
        else onCreate?.();
      }}
    >
      <fieldset disabled={disabled}>
        {(!connection || connection.route === "custom") && (
          <CustomFields id={id} draft={draft} edit={edit} withoutCredentials={withoutCredentials} />
        )}
        {connection && connection.route !== "custom" && (
          <p class="provider-settings-secondary">
            {providerLabel(connection)} ·{" "}
            {connection.api === "openAIResponses" ? "Responses" : "Chat Completions"}
          </p>
        )}
      </fieldset>
      <div class="provider-settings-actions">
        <button
          type="submit"
          class="provider-settings-primary"
          disabled={disabled || submitDisabled}
        >
          {connection ? "Save changes" : "Add provider"}
        </button>
      </div>
    </form>
  );
}

function CustomFields({
  id,
  draft,
  edit,
  withoutCredentials,
}: {
  id: string;
  draft: ConnectionBindingDraft;
  edit: (update: Partial<ConnectionBindingDraft>) => void;
  withoutCredentials: boolean;
}) {
  return (
    <>
      <label class="provider-settings-field">
        Endpoint
        <input
          type="url"
          required
          value={draft.endpoint}
          autoComplete="off"
          spellcheck={false}
          placeholder="https://example.com/v1/"
          onInput={(event) => edit({ endpoint: event.currentTarget.value })}
        />
      </label>
      <details class="provider-settings-details">
        <summary>Advanced</summary>
        <div class="provider-settings-form-options">
          <fieldset class="provider-settings-choices">
            <legend>Protocol</legend>
            {(
              [
                ["openAIResponses", "Responses"],
                ["openAIChatCompletions", "Chat Completions"],
              ] as const
            ).map(([value, label]) => (
              <label key={value}>
                <input
                  type="radio"
                  name={`${id}-api`}
                  checked={draft.api === value}
                  onChange={() => edit({ api: value })}
                />
                {label}
              </label>
            ))}
          </fieldset>
          {withoutCredentials ? (
            <p class="provider-settings-secondary">Authentication: None</p>
          ) : (
            <fieldset class="provider-settings-choices">
              <legend>Authentication</legend>
              {(
                [
                  ["apiKey", "API key"],
                  ["none", "None"],
                ] as const
              ).map(([value, label]) => (
                <label key={value}>
                  <input
                    type="radio"
                    name={`${id}-auth`}
                    checked={draft.authentication === value}
                    onChange={() => edit({ authentication: value })}
                  />
                  {label}
                </label>
              ))}
            </fieldset>
          )}
        </div>
      </details>
      {draft.endpoint.trim().toLowerCase().startsWith("http:") && (
        <p class="provider-settings-warning">
          {withoutCredentials
            ? "HTTP does not protect requests in transit."
            : "HTTP does not protect keys or requests in transit."}
        </p>
      )}
    </>
  );
}
