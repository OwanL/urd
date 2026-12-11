import "./provider-settings.css";
import type { ComponentChildren, RefObject } from "preact";
import { useCallback, useLayoutEffect, useRef, useState } from "preact/hooks";
import { ProfileSecretsStatus } from "../../profile-secrets/ProfileSecretsStatus.tsx";
import { useProfileSecrets } from "../../profile-secrets/useProfileSecrets.ts";
import { Icon } from "../../controls/Icon.tsx";
import type { ProviderConnection } from "../ProviderConnection.ts";
import { providerLabel } from "../ProviderLabel.ts";
import { ConnectionForm } from "./ConnectionForm.tsx";
import { ProviderBucketSuggestions } from "./ProviderBucketSuggestions.tsx";
import { ProviderChooser } from "./ProviderChooser.tsx";
import { ProviderConnectionConfirmation } from "./ProviderConnectionConfirmation.tsx";
import { ProviderConnectionDetail } from "./ProviderConnectionDetail.tsx";
import { ProviderSettingsFeedback } from "./ProviderSettingsFeedback.tsx";
import { ProviderSettingsOverview, type ProviderSearch } from "./ProviderSettingsOverview.tsx";
import { connectionStatus } from "./ProviderSettingsPresentation.ts";
import { matchesConnection, providerSetupState } from "./ProviderConnectionStatus.ts";
import type { ProviderChoice } from "./ProviderSettingsTypes.ts";
import type { ProviderSettingsState } from "./useProviderSettings.ts";

interface Presentation {
  screen: "overview" | "chooser" | "custom" | "detail";
  connectionId: string | null;
  creating: ReadonlySet<string> | null;
  returnId: string | null;
  setup?: boolean;
  withoutCredentials?: boolean;
}

// Settings unmounts its content when closed. Keep navigation with its command owner.
const presentations = new WeakMap<ProviderSettingsState["actions"], Presentation>();

export function ProviderSettings({
  state,
  search,
  initialScreen = "overview",
  onboarding = false,
  renderLayout,
}: ProviderSettingsProps) {
  const { actions } = state;
  const heading = useRef<HTMLHeadingElement>(null);
  const surface = useRef<HTMLElement>(null);
  const overviewControl = useRef<HTMLButtonElement>(null);
  const secretNotice = useRef<HTMLDivElement>(null);
  const skipCredentialSetup = useRef<HTMLButtonElement>(null);
  const restoreNoticeFocus = () => {
    const focused = document.activeElement;
    if (secretNotice.current?.contains(focused) || skipCredentialSetup.current?.contains(focused))
      (heading.current ?? surface.current)?.focus();
  };
  const secrets = useProfileSecrets(state.active ? state.profileSecrets : undefined, () => {
    restoreNoticeFocus();
    actions.refreshAfterSecrets();
  });
  const credentialsReady = secrets.view.state === "available";
  const checkingCredentials =
    secrets.view.state === "checking" ||
    secrets.view.state === "initializing" ||
    secrets.view.state === "retrying";
  const focusRequested = useRef(false);
  const [presentation, setPresentation] = useState<Presentation>(
    () =>
      presentations.get(actions) ?? {
        screen: initialScreen,
        connectionId: null,
        creating: null,
        returnId: null,
      },
  );
  const { screen, connectionId, creating, returnId, withoutCredentials = false } = presentation;
  const credentialSetup = screen === "chooser" && !withoutCredentials && !credentialsReady;
  const show = useCallback(
    (next: Presentation) => {
      focusRequested.current = true;
      presentations.set(actions, next);
      setPresentation(next);
    },
    [actions],
  );
  const connection = state.connections.find(({ id }) => id === connectionId);

  useLayoutEffect(() => {
    // Only a successful create selects a new ID. Rejections and uncertain reads stay put.
    if (
      creating &&
      state.selectedId &&
      !creating.has(state.selectedId) &&
      state.connections.some((item) => item.id === state.selectedId)
    )
      show({
        screen: "detail",
        connectionId: state.selectedId,
        creating: null,
        returnId: null,
        setup: true,
      });
  }, [creating, state.selectedId, state.connections, show]);

  useLayoutEffect(() => {
    if (screen === "detail" && !connection && state.loaded && !state.pending)
      show({ screen: "overview", connectionId: null, creating: null, returnId: null });
  }, [screen, connection, state.loaded, state.pending, show]);

  useLayoutEffect(() => {
    if (!focusRequested.current) return;
    focusRequested.current = false;
    if (screen === "overview") {
      const control = overviewControl.current;
      (control && !control.disabled ? control : surface.current)?.focus();
    } else heading.current?.focus();
  }, [presentation, screen]);

  if (!state.active) return null;
  const complete = state.connections.filter(
    (item) => providerSetupState(item, state.credentials[item.id]) === "complete",
  );
  const unfinished = state.connections.filter(
    (item) => providerSetupState(item, state.credentials[item.id]) === "incomplete",
  );
  const unknown = state.connections.filter(
    (item) => providerSetupState(item, state.credentials[item.id]) === "unknown",
  );
  const visible = complete.filter((item) => matchesConnection(item, search?.value ?? ""));
  const setup = connection && providerSetupState(connection, state.credentials[connection.id]);
  const bucketSetup = presentation.setup ? state.bucketSetup : null;
  const reviewingBuckets = bucketSetup !== null && bucketSetup.phase !== "finished";
  const canEdit =
    state.pending === null &&
    !state.uncertain &&
    state.confirmation === null &&
    bucketSetup?.phase !== "saving";
  const canNavigate = state.confirmation === null;
  const overview = () => {
    actions.select(null);
    show({ screen: "overview", connectionId: null, creating: null, returnId: connectionId });
  };
  const chooser = (withoutCredentials = false) => {
    actions.select(null);
    show({
      screen: "chooser",
      connectionId: null,
      creating: null,
      returnId: null,
      withoutCredentials,
    });
  };
  const open = (item: ProviderConnection, setup = false) => {
    actions.select(item.id);
    show({
      screen: "detail",
      connectionId: item.id,
      creating: null,
      returnId: item.id,
      setup,
    });
  };
  const backToChooser = screen === "custom" || (screen === "detail" && setup !== "complete");
  const waitingForCustomCredentials =
    state.add.authentication !== "none" && (withoutCredentials || !credentialsReady);
  const create = (signIn = false) => {
    if (!canEdit || (screen === "custom" && waitingForCustomCredentials)) return;
    show({ ...presentation, creating: new Set(state.connections.map(({ id }) => id)) });
    actions.select(null);
    void (signIn ? actions.createAndSignIn() : actions.create());
  };
  const choose = (choice: ProviderChoice) => {
    const custom = choice === "custom" || choice === "ollama";
    if (!canEdit || credentialSetup || (withoutCredentials && !custom)) return;
    actions.chooseProvider(choice);
    if (custom) {
      if (withoutCredentials) actions.editAdd({ authentication: "none" });
      actions.select(null);
      show({
        screen: "custom",
        connectionId: null,
        creating: null,
        returnId: null,
        withoutCredentials,
      });
    } else create(choice === "chatGpt" || choice === "gitHubCopilot");
  };

  const showSecrets =
    (screen === "overview" && secrets.view.state !== "checking") ||
    credentialSetup ||
    (screen === "custom" && !withoutCredentials && state.add.authentication !== "none") ||
    (screen === "detail" && connection && connection.authentication !== "none");
  const storageNotice = showSecrets && (
    <ProfileSecretsStatus
      view={secrets.view}
      noticeRef={secretNotice}
      setup={credentialSetup}
      showAvailable={screen === "overview"}
      onRetry={() => {
        restoreNoticeFocus();
        secrets.retry();
      }}
      onCopied={secrets.watchRepair}
    />
  );
  const panelTitle =
    screen === "chooser"
      ? credentialSetup
        ? "Set up credential storage"
        : "How do you want to connect?"
      : screen === "custom"
        ? state.add.choice === "ollama"
          ? "Ollama"
          : "Custom provider"
        : connection
          ? providerLabel(connection)
          : "Provider unavailable";
  const credentialAlternative =
    screen === "chooser" && (withoutCredentials || (credentialSetup && !checkingCredentials));

  const content = (
    <section
      ref={surface}
      tabIndex={-1}
      class={`provider-settings${credentialSetup ? " provider-settings-credential-setup" : ""}`}
      data-screen={screen}
      aria-label="Providers"
      aria-busy={state.reading}
    >
      {screen === "overview" && storageNotice}
      {screen !== "overview" &&
        (!onboarding || screen !== "chooser" || state.connections.length > 0) && (
          <button
            type="button"
            class="provider-settings-back"
            disabled={!canNavigate}
            onClick={() => (backToChooser ? chooser(withoutCredentials) : overview())}
          >
            <Icon name="chevron" />
            {backToChooser ? "Back to add provider" : "Back to providers"}
          </button>
        )}

      {screen === "overview" ? (
        <ProviderSettingsOverview
          state={state}
          search={search}
          visible={visible}
          complete={complete}
          unknown={unknown}
          canEdit={canEdit}
          canNavigate={canNavigate}
          returnId={returnId}
          overviewControl={overviewControl}
          onAddProvider={() => chooser()}
          onOpenConnection={open}
        />
      ) : (
        <>
          <header class="provider-settings-panel-heading">
            <h3 ref={heading} tabIndex={-1}>
              {panelTitle}
            </h3>
            {connection && (
              <p class="provider-settings-secondary">{connectionStatus(state, connection)}</p>
            )}
          </header>
          {storageNotice}
          {screen === "chooser" && !credentialSetup && (
            <ProviderChooser
              state={state}
              unfinished={unfinished}
              unknown={unknown}
              canEdit={canEdit}
              canNavigate={canNavigate}
              withoutCredentials={withoutCredentials}
              onChoose={choose}
              onOpenConnection={open}
              onRemoveConnection={(item) => actions.requestConfirmation("remove", item)}
            />
          )}
          {screen === "custom" && (
            <ConnectionForm
              state={state}
              disabled={!canEdit}
              submitDisabled={waitingForCustomCredentials}
              withoutCredentials={withoutCredentials}
              onCreate={create}
            />
          )}
          {screen === "detail" && connection && (
            <>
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
                    actions.skipBucketSuggestions();
                    heading.current?.focus();
                  }}
                  onConfirm={() => {
                    heading.current?.focus();
                    void actions.confirmBucketSuggestions();
                  }}
                />
              )}
              {!reviewingBuckets && (
                <ProviderConnectionDetail
                  key={connection.id}
                  state={state}
                  connection={connection}
                  disabled={!canEdit}
                  credentialsReady={credentialsReady}
                  inSetup={onboarding || !!presentation.setup}
                />
              )}
              {!onboarding && presentation.setup && setup === "complete" && !reviewingBuckets && (
                <div class="provider-settings-actions">
                  <button type="button" disabled={!canNavigate} onClick={overview}>
                    Done
                  </button>
                </div>
              )}
            </>
          )}
        </>
      )}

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
            onClick={() => chooser(credentialSetup)}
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
      ? { ref: skipCredentialSetup, disabled: !canNavigate, onClick: () => chooser(true) }
      : null;
  return renderLayout ? renderLayout(content, footerAction) : content;
}

export interface ProviderCredentialAction {
  ref: RefObject<HTMLButtonElement | null>;
  disabled: boolean;
  onClick(): void;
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
