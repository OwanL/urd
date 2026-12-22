import "./provider-settings.css";
import type { ComponentChildren, RefObject } from "preact";
import { useId, useLayoutEffect, useRef } from "preact/hooks";
import { ProfileSecretsStatus } from "../../profile-secrets/ProfileSecretsStatus.tsx";
import { useProfileSecrets } from "../../profile-secrets/useProfileSecrets.ts";
import { Icon } from "../../controls/Icon.tsx";
import type { ProviderConnection } from "../ProviderConnection.ts";
import { providerLabel } from "../ProviderLabel.ts";
import { ConnectionForm } from "./ConnectionForm.tsx";
import { ProviderBucketSuggestions } from "./ProviderBucketSuggestions.tsx";
import { ProviderConnectionConfirmation } from "./ProviderConnectionConfirmation.tsx";
import { ProviderConnectionDetail } from "./ProviderConnectionDetail.tsx";
import { ProviderSettingsFeedback } from "./ProviderSettingsFeedback.tsx";
import { connectionStatus } from "./ProviderSettingsPresentation.ts";
import { matchesConnection, providerSetupState } from "./ProviderConnectionStatus.ts";
import type { ProviderChoice } from "./ProviderSettingsTypes.ts";
import type { ProviderSettingsState } from "./useProviderSettings.ts";

const choices: readonly [ProviderChoice, string][] = [
  ["chatGpt", "Sign in with ChatGPT"],
  ["gitHubCopilot", "Sign in with GitHub Copilot"],
  ["openAI", "Use an OpenAI API key"],
  ["ollama", "Ollama"],
  ["custom", "Custom endpoint"],
];

export function ProviderSettings({
  state,
  search,
  initialScreen = "overview",
  onboarding = false,
  renderLayout,
}: ProviderSettingsProps) {
  const id = useId();
  const { actions, panel = { kind: initialScreen }, setPanel, creating } = state;
  const heading = useRef<HTMLHeadingElement>(null);
  const surface = useRef<HTMLElement>(null);
  const addButton = useRef<HTMLButtonElement>(null);
  const focusHeading = useRef(false);
  const secretNotice = useRef<HTMLDivElement>(null);
  const skipCredentialSetup = useRef<HTMLButtonElement>(null);
  const secrets = useProfileSecrets(state.active ? state.profileSecrets : undefined, () => {
    restoreNoticeFocus();
    actions.refreshAfterSecrets();
  });
  const credentialsReady = secrets.view.state === "available";
  const checkingCredentials =
    secrets.view.state === "checking" ||
    secrets.view.state === "initializing" ||
    secrets.view.state === "retrying";
  const custom = panel.kind === "custom";
  const adding = custom || panel.kind === "chooser";
  const withoutCredentials = "withoutCredentials" in panel && !!panel.withoutCredentials;
  const expandedId = panel.kind === "connection" ? panel.id : null;
  const connection = state.connections.find(({ id }) => id === expandedId);
  const credentialSetup = adding && !withoutCredentials && !credentialsReady;
  const waitingForCustomCredentials =
    state.add.authentication !== "none" && (withoutCredentials || !credentialsReady);
  const canEdit =
    state.pending === null &&
    !state.uncertain &&
    state.confirmation === null &&
    state.bucketSetup?.phase !== "saving";
  const canNavigate = state.confirmation === null;
  const visibleConnections = state.connections.filter((item) =>
    matchesConnection(item, search?.value ?? ""),
  );
  const bucketSetup = state.bucketSetup;
  const reviewingBuckets = bucketSetup !== null && bucketSetup.phase !== "finished";
  const showSecrets =
    (!adding && secrets.view.state !== "checking") ||
    credentialSetup ||
    (custom && state.add.authentication !== "none") ||
    (connection !== undefined && connection.authentication !== "none");

  useLayoutEffect(() => {
    if (focusHeading.current) {
      focusHeading.current = false;
      heading.current?.focus();
    }
  }, [custom, expandedId, withoutCredentials]);
  useLayoutEffect(() => {
    const known = creating.current;
    if (!known) return;
    const created = state.connections.find((item) => item.id === state.selectedId);
    if (created && !known.has(created.id)) {
      creating.current = null;
      if (search && !matchesConnection(created, search.value)) search.onChange("");
      focusHeading.current = true;
      setPanel({ kind: "connection", id: created.id });
    } else if (state.pending !== "add" && state.pending !== "beginSignIn") creating.current = null;
  }, [creating, setPanel, state.connections, state.pending, state.selectedId, search]);
  useLayoutEffect(() => {
    if (expandedId && state.loaded && !state.pending && !connection) {
      setPanel({ kind: "overview" });
      addButton.current?.focus();
    }
  }, [connection, expandedId, setPanel, state.loaded, state.pending]);

  if (!state.active) return null;

  function restoreNoticeFocus(): void {
    const focused = document.activeElement;
    if (secretNotice.current?.contains(focused) || skipCredentialSetup.current?.contains(focused))
      (heading.current ?? surface.current)?.focus();
  }

  function toggleCredentialSetup(): void {
    focusHeading.current = true;
    setPanel({ kind: "chooser", withoutCredentials: !withoutCredentials });
  }

  function choose(choice: ProviderChoice): void {
    if (
      !canEdit ||
      credentialSetup ||
      (withoutCredentials && choice !== "custom" && choice !== "ollama")
    )
      return;
    actions.chooseProvider(choice);
    if (choice === "custom" || choice === "ollama") {
      if (withoutCredentials) actions.editAdd({ authentication: "none" });
      focusHeading.current = true;
      setPanel({ kind: "custom", withoutCredentials });
      return;
    }
    create(choice === "chatGpt" || choice === "gitHubCopilot");
  }

  function create(signIn = false): void {
    if (!canEdit || (custom && waitingForCustomCredentials)) return;
    creating.current = new Set(state.connections.map(({ id }) => id));
    actions.select(null);
    void (signIn ? actions.createAndSignIn() : actions.create());
  }

  function toggleAdding(): void {
    if (!canNavigate) return;
    actions.select(null);
    setPanel({ kind: adding ? "overview" : "chooser" });
  }

  function toggleConnection(item: ProviderConnection): void {
    if (!canNavigate) return;
    const next = expandedId === item.id ? null : item.id;
    actions.select(next);
    setPanel(next ? { kind: "connection", id: next } : { kind: "overview" });
  }

  const storageNotice = showSecrets && (
    <ProfileSecretsStatus
      view={secrets.view}
      noticeRef={secretNotice}
      setup={credentialSetup}
      showAvailable={!adding}
      onRetry={() => {
        restoreNoticeFocus();
        secrets.retry();
      }}
      onCopied={secrets.watchRepair}
    />
  );
  const credentialAlternative =
    adding && (withoutCredentials || (credentialSetup && !checkingCredentials));
  const content = (
    <section
      ref={surface}
      tabIndex={-1}
      class={`provider-settings${credentialSetup ? " provider-settings-credential-setup" : ""}`}
      aria-label="Providers"
      aria-busy={state.reading}
    >
      {storageNotice}
      <div class="provider-settings-overview-controls">
        {search && (
          <label class="provider-settings-search">
            <Icon name="search" />
            <input
              ref={search.inputRef}
              type="search"
              aria-label="Search providers"
              placeholder="Search providers…"
              value={search.value}
              onInput={(event) => search.onChange(event.currentTarget.value)}
            />
          </label>
        )}
        <button
          ref={addButton}
          type="button"
          class="provider-settings-add"
          aria-expanded={adding}
          disabled={!canNavigate}
          onClick={toggleAdding}
        >
          {adding ? "Cancel adding" : "Add provider"}
        </button>
      </div>

      {adding && (
        <section class="provider-settings-add-panel" aria-label="Add provider">
          {credentialSetup ? (
            <h3 ref={heading} tabIndex={-1}>
              Set up credential storage
            </h3>
          ) : custom ? (
            <>
              <h3 ref={heading} tabIndex={-1}>
                {state.add.choice === "ollama" ? "Ollama" : "Custom provider"}
              </h3>
              <ConnectionForm
                state={state}
                disabled={!canEdit}
                submitDisabled={waitingForCustomCredentials}
                withoutCredentials={withoutCredentials}
                onCreate={() => create()}
              />
            </>
          ) : (
            <>
              <h3 ref={heading} tabIndex={-1}>
                {onboarding ? "How do you want to connect?" : "Choose a provider"}
              </h3>
              {!withoutCredentials && (
                <p class="provider-settings-secondary">
                  ChatGPT uses your plan’s Codex access. OpenAI API usage is billed separately.
                </p>
              )}
              <ul class="provider-settings-provider-choices" aria-label="Choose a provider">
                {choices
                  .filter(
                    ([choice]) => !withoutCredentials || choice === "custom" || choice === "ollama",
                  )
                  .map(([choice, label]) => (
                    <li key={choice}>
                      <button type="button" disabled={!canEdit} onClick={() => choose(choice)}>
                        {label}
                      </button>
                    </li>
                  ))}
              </ul>
            </>
          )}
        </section>
      )}

      {!state.loaded && (
        <p class="provider-settings-secondary">
          {state.reading ? "Checking provider setup…" : "Saved providers have not been read."}
        </p>
      )}
      {state.loaded && !state.connections.length && !state.errors.connections && (
        <p class="provider-settings-secondary">No providers set up.</p>
      )}
      {state.loaded && !!state.connections.length && !visibleConnections.length && (
        <p class="provider-settings-secondary">No matching providers.</p>
      )}
      <ul class="provider-settings-connections" aria-label="Saved providers">
        {visibleConnections.map((item, index) => {
          const expanded = expandedId === item.id;
          const detailsId = `${id}-provider-${index}`;
          const status = connectionStatus(state, item);
          const discoveryFailed = state.discovery.get(item.id)?.phase === "failed";
          return (
            <li key={item.id}>
              <button
                type="button"
                class={`provider-settings-connection${expanded ? " is-expanded" : ""}`}
                aria-label={providerLabel(item)}
                aria-describedby={`${id}-status-${index}`}
                aria-expanded={expanded}
                aria-controls={expanded ? detailsId : undefined}
                disabled={!canNavigate}
                onClick={() => toggleConnection(item)}
              >
                <strong>{providerLabel(item)}</strong>
                <span id={`${id}-status-${index}`} class="provider-settings-secondary">
                  {discoveryFailed ? "Could not refresh models" : status}
                </span>
                <Icon name="chevron" />
              </button>
              {expanded && connection && (
                <div id={detailsId} class="provider-settings-expanded">
                  <header class="provider-settings-panel-heading">
                    <h3 ref={heading} tabIndex={-1}>
                      {providerLabel(connection)}
                    </h3>
                    <p class="provider-settings-secondary">{status}</p>
                  </header>
                  {bucketSetup && (
                    <ProviderBucketSuggestions
                      setup={bucketSetup}
                      loadingLabel={
                        state.discovery.get(connection.id)?.phase === "refreshing"
                          ? "Refreshing models…"
                          : "Checking for suggestions…"
                      }
                      disabled={!canEdit}
                      onSkip={() => {
                        heading.current?.focus();
                        actions.skipBucketSuggestions();
                      }}
                      onConfirm={() => {
                        heading.current?.focus();
                        void actions.confirmBucketSuggestions();
                      }}
                    />
                  )}
                  {!reviewingBuckets && (
                    <ProviderConnectionDetail
                      state={state}
                      connection={connection}
                      disabled={!canEdit}
                      credentialsReady={credentialsReady}
                      inSetup={
                        providerSetupState(connection, state.credentials[connection.id]) !==
                        "complete"
                      }
                    />
                  )}
                </div>
              )}
            </li>
          );
        })}
      </ul>

      {state.confirmation && (
        <ProviderConnectionConfirmation
          state={state}
          incompleteSetup={
            providerSetupState(
              state.confirmation.connection,
              state.credentials[state.confirmation.connection.id],
            ) === "incomplete"
          }
        />
      )}
      <ProviderSettingsFeedback state={state} />
      {credentialAlternative && (!onboarding || !credentialSetup) && (
        <div class="provider-settings-credential-alternative">
          <button
            ref={credentialSetup ? skipCredentialSetup : null}
            type="button"
            onClick={toggleCredentialSetup}
            disabled={!canNavigate}
          >
            {credentialSetup
              ? "Continue without secure storage"
              : credentialsReady
                ? "Show all provider options"
                : "Set up credential storage"}
          </button>
        </div>
      )}
    </section>
  );
  const footerAction =
    credentialSetup && !checkingCredentials
      ? {
          ref: skipCredentialSetup,
          disabled: !canNavigate,
          onClick: toggleCredentialSetup,
        }
      : null;
  return renderLayout ? renderLayout(content, footerAction) : content;
}

export interface ProviderCredentialAction {
  ref: RefObject<HTMLButtonElement | null>;
  disabled: boolean;
  onClick(): void;
}

interface ProviderSearch {
  value: string;
  onChange(value: string): void;
  inputRef: RefObject<HTMLInputElement | null>;
}

interface ProviderSettingsProps {
  state: ProviderSettingsState;
  search?: ProviderSearch;
  initialScreen?: "overview" | "chooser";
  onboarding?: boolean;
  renderLayout?: (
    content: ComponentChildren,
    action: ProviderCredentialAction | null,
  ) => ComponentChildren;
}
