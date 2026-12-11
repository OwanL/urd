import "./provider-settings.css";
import { useCallback, useLayoutEffect, useRef, useState } from "preact/hooks";
import { ProfileSecretsStatus } from "../../profile-secrets/ProfileSecretsStatus.tsx";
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
}

// Settings unmounts its content when closed. Keep navigation with its command owner.
const presentations = new WeakMap<ProviderSettingsState["actions"], Presentation>();

export function ProviderSettings({
  state,
  search,
  initialScreen = "overview",
  onboarding = false,
}: ProviderSettingsProps) {
  const { actions } = state;
  const heading = useRef<HTMLHeadingElement>(null);
  const surface = useRef<HTMLElement>(null);
  const overviewControl = useRef<HTMLButtonElement>(null);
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
  const { screen, connectionId, creating, returnId } = presentation;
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
  const chooser = () => {
    actions.select(null);
    show({ screen: "chooser", connectionId: null, creating: null, returnId: null });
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
  const create = (signIn = false) => {
    if (!canEdit) return;
    show({ ...presentation, creating: new Set(state.connections.map(({ id }) => id)) });
    actions.select(null);
    void (signIn ? actions.createAndSignIn() : actions.create());
  };
  const choose = (choice: ProviderChoice) => {
    actions.chooseProvider(choice);
    if (choice === "custom" || choice === "ollama") {
      actions.select(null);
      show({ screen: "custom", connectionId: null, creating: null, returnId: null });
    } else create(choice === "chatGpt" || choice === "gitHubCopilot");
  };

  return (
    <section
      ref={surface}
      tabIndex={-1}
      class="provider-settings"
      aria-label="Providers"
      aria-busy={state.reading}
    >
      {state.profileSecrets && (
        <ProfileSecretsStatus
          client={state.profileSecrets}
          onAvailable={actions.refreshAfterSecrets.bind(actions)}
        />
      )}
      {screen !== "overview" && (screen !== "chooser" || state.connections.length > 0) && (
        <button
          type="button"
          class="provider-settings-back"
          disabled={!canNavigate}
          onClick={backToChooser ? chooser : overview}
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
          onAddProvider={chooser}
          onOpenConnection={open}
        />
      ) : (
        <>
          <header class="provider-settings-panel-heading">
            <h3 ref={heading} tabIndex={-1}>
              {screen === "chooser"
                ? "How do you want to connect?"
                : screen === "custom"
                  ? state.add.choice === "ollama"
                    ? "Ollama"
                    : "Custom provider"
                  : connection
                    ? providerLabel(connection)
                    : "Provider unavailable"}
            </h3>
            {connection && (
              <p class="provider-settings-secondary">{connectionStatus(state, connection)}</p>
            )}
          </header>
          {screen === "chooser" && (
            <ProviderChooser
              state={state}
              unfinished={unfinished}
              unknown={unknown}
              canEdit={canEdit}
              canNavigate={canNavigate}
              onChoose={choose}
              onOpenConnection={open}
              onRemoveConnection={(item) => actions.requestConfirmation("remove", item)}
            />
          )}
          {screen === "custom" && (
            <ConnectionForm state={state} disabled={!canEdit} onCreate={create} />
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
    </section>
  );
}

interface ProviderSettingsProps {
  state: ProviderSettingsState;
  search?: ProviderSearch;
  initialScreen?: "overview" | "chooser";
  onboarding?: boolean;
}
