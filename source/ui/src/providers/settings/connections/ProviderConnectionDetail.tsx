import "./provider-connection-detail.css";
import { Icon } from "../../../controls/Icon.tsx";
import type { ProviderConnection } from "../../ProviderConnection.ts";
import { usesDeviceSignIn } from "../../ProviderSignIn.ts";
import { credentialState, providerReady, signInPending } from "../../ProviderConnectionStatus.ts";
import { authorizationLink } from "./ProviderSignInTab.ts";
import {
  copilotSignInError,
  credentialsUnavailableMessage,
  openCodeGoSignInError,
} from "../ProviderSettingsPresentation.ts";
import { ProviderApiKeyForm } from "./ProviderApiKeyForm.tsx";
import { ProviderModelCatalog } from "../models/ProviderModelCatalog.tsx";
import { ConnectionForm } from "./ConnectionForm.tsx";
import type { ProviderSettingsState } from "../useProviderSettings.ts";

export function ProviderConnectionDetail({
  state,
  connection,
  disabled,
  credentialsReady,
  inSetup,
}: {
  state: ProviderSettingsState;
  connection: ProviderConnection;
  disabled: boolean;
  credentialsReady: boolean;
  inSetup: boolean;
}) {
  const { actions } = state;
  const credential = state.credentials[connection.id];
  const signIn = state.signIns[connection.id];
  const pendingSignIn = !!signIn && signInPending(signIn);
  const unavailable = connection.authentication !== "none" && !!credential?.credentialsUnavailable;
  const hasCredentials = !!credential?.hasCredentials;
  const status = credentialState(connection, credential);
  const canSignIn =
    status === "noCredentials" || status === "signInRequired" || status === "planAccessMissing";
  const copilot = connection.route === "gitHubCopilot";
  const openCodeGo = connection.route === "openCodeGo";
  const deviceSignIn = usesDeviceSignIn(connection.route);
  const oauth = deviceSignIn || connection.route === "chatGpt";
  const url = authorizationLink(signIn?.authorizationUrl ?? null);
  const signInError = copilot
    ? copilotSignInError(signIn?.error ?? null)
    : openCodeGo
      ? openCodeGoSignInError(signIn?.error ?? null)
      : signIn?.error;
  const ready = providerReady(connection, credential) && !pendingSignIn;
  const discovery = state.discovery.get(connection.id);

  return (
    <>
      {state.errors[`credentials:${connection.id}`] && (
        <p class="provider-settings-error">{state.errors[`credentials:${connection.id}`]}</p>
      )}
      {credentialsReady && unavailable && (
        <p class="provider-settings-error">{credentialsUnavailableMessage}</p>
      )}
      {!unavailable &&
        connection.authentication === "apiKey" &&
        credentialsReady &&
        credential &&
        !hasCredentials && (
          <ProviderApiKeyForm
            state={state}
            connection={connection}
            disabled={disabled}
            inSetup={inSetup}
          />
        )}
      {!unavailable && oauth && credential && (
        <div class="provider-settings-auth">
          {signInError && <p class="provider-settings-error">{signInError}</p>}
          {signIn &&
            !(deviceSignIn && signInError) &&
            ["expired", "failed", "cancelled"].includes(signIn.status) && (
              <p
                class={
                  signIn.status === "cancelled"
                    ? "provider-settings-secondary"
                    : "provider-settings-error"
                }
              >
                {signIn.status === "expired"
                  ? "Sign-in expired."
                  : signIn.status === "cancelled"
                    ? "Sign-in cancelled."
                    : "Sign-in failed."}
              </p>
            )}
          {state.errors[`signIn:${connection.id}`] && (
            <p class="provider-settings-error">{state.errors[`signIn:${connection.id}`]}</p>
          )}
          {connection.route === "chatGpt" && status === "planAccessMissing" && !pendingSignIn && (
            <p>
              This sign-in did not grant Codex access. Sign in with a ChatGPT account that has it.
            </p>
          )}
          {pendingSignIn ? (
            <>
              {credentialsReady &&
                deviceSignIn &&
                signIn.status === "pending" &&
                signIn.userCode && (
                  <label class="provider-settings-field provider-settings-device-code">
                    {copilot ? "Code to enter on GitHub" : "Code to confirm on OpenCode Console"}
                    <input
                      type="text"
                      value={signIn.userCode}
                      size={signIn.userCode.length}
                      readOnly
                      onFocus={(event) => event.currentTarget.select()}
                    />
                  </label>
                )}
              {credentialsReady && openCodeGo && signIn.status === "pending" && (
                <p class="provider-settings-secondary">
                  OpenCode may show “Unknown app”. Only approve if the code matches.
                </p>
              )}
              <div class="provider-settings-actions">
                {credentialsReady &&
                  (deviceSignIn || state.blockedSignIns[connection.id]) &&
                  signIn.status === "pending" &&
                  url && (
                    <a
                      class="provider-settings-action"
                      href={url}
                      target="_blank"
                      rel="noopener noreferrer"
                    >
                      {copilot ? "Open GitHub ↗" : "Continue in browser ↗"}
                    </a>
                  )}
                <button
                  type="button"
                  disabled={disabled}
                  onClick={() => {
                    void actions.cancelSignIn(signIn);
                  }}
                >
                  Cancel
                </button>
              </div>
            </>
          ) : (
            credentialsReady &&
            canSignIn && (
              <button
                type="button"
                disabled={disabled}
                onClick={() => {
                  void actions.beginSignIn(connection, inSetup);
                }}
              >
                {copilot
                  ? "Sign in with GitHub"
                  : openCodeGo
                    ? "Sign in with OpenCode Go"
                    : "Sign in with ChatGPT"}
              </button>
            )
          )}
        </div>
      )}
      {discovery?.phase === "refreshing" && (
        <p role="status" class="provider-settings-secondary">
          Refreshing models…
        </p>
      )}
      {ready && discovery && "message" in discovery && (
        <div class="provider-settings-auth">
          <p
            role="status"
            class={
              discovery.phase === "failed"
                ? "provider-settings-error"
                : "provider-settings-secondary"
            }
          >
            {discovery.message}
          </p>
          {discovery.phase === "failed" && (
            <button
              type="button"
              disabled={disabled}
              onClick={() => void actions.retryModels(connection)}
            >
              Retry models
            </button>
          )}
        </div>
      )}

      {connection.route === "custom" && (
        <details class="provider-settings-disclosure">
          <summary>
            <span>Edit connection</span>
            <Icon name="chevron" />
          </summary>
          <ConnectionForm
            state={state}
            connection={connection}
            disabled={disabled || unavailable}
          />
        </details>
      )}
      {(credential?.accountLabel || credential?.expiresAt || pendingSignIn) && (
        <details class="provider-settings-disclosure">
          <summary>
            <span>Account details</span>
            <Icon name="chevron" />
          </summary>
          <div class="provider-settings-secondary">
            {credential?.accountLabel && <p>Account: {credential.accountLabel}</p>}
            {credential?.expiresAt && (
              <p>Credentials expire: {displayDate(credential.expiresAt)}</p>
            )}
            {pendingSignIn && <p>Sign-in expires: {displayDate(signIn.expiresAt)}</p>}
          </div>
        </details>
      )}
      <ProviderModelCatalog state={state} connection={connection} disabled={disabled} />
    </>
  );
}

function displayDate(value: string): string {
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? "Unknown" : date.toLocaleString();
}
