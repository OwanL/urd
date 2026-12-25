import { useLayoutEffect, useRef } from "preact/hooks";
import { providerLabel } from "../../ProviderLabel.ts";
import type { ProviderSettingsState } from "../useProviderSettings.ts";
import { confirmationText } from "../ProviderSettingsPresentation.ts";

export function ProviderConnectionConfirmation({
  state,
  incompleteSetup = false,
}: {
  state: ProviderSettingsState;
  incompleteSetup?: boolean;
}) {
  const confirmation = state.confirmation;
  const keep = useRef<HTMLButtonElement>(null);
  useLayoutEffect(() => keep.current?.focus(), []);
  if (!confirmation) return null;
  const { connection } = confirmation;
  const unavailable =
    connection.authentication !== "none" &&
    !!state.credentials[connection.id]?.credentialsUnavailable;
  return (
    <div class="provider-settings-confirmation" role="group" aria-label="Confirm connection change">
      <p>
        {incompleteSetup && confirmation.kind === "remove"
          ? `Remove unfinished setup for “${providerLabel(confirmation.connection)}”? This deletes its local configuration.`
          : confirmationText(confirmation.kind, confirmation.connection)}
      </p>
      <div class="provider-settings-actions">
        <button
          type="button"
          class="provider-settings-danger"
          disabled={unavailable}
          onClick={() => {
            void state.actions.confirm();
          }}
        >
          Confirm{" "}
          {confirmation.kind === "binding"
            ? "binding change"
            : confirmation.kind === "remove"
              ? incompleteSetup
                ? "setup removal"
                : "local removal"
              : "disconnect"}
        </button>
        <button ref={keep} type="button" onClick={() => state.actions.dismissConfirmation()}>
          Keep connection
        </button>
      </div>
    </div>
  );
}
