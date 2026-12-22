import type { ComponentChildren } from "preact";
import {
  useCallback,
  useEffect,
  useId,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
} from "preact/hooks";
import { FolderPicker } from "../folder-browser/FolderPicker.tsx";
import { requestJson } from "../http/Requests.ts";
import { areModelBucketsConfigured } from "../preferences/ModelBucketSelection.ts";
import { PreferencesClient } from "../preferences/PreferencesClient.ts";
import { WorkingDirectoryConflict } from "../preferences/WorkingDirectoryConflict.tsx";
import { PreferencesContext, usePreferences } from "../preferences/usePreferences.ts";
import { useWorkingDirectoryDraft } from "../preferences/useWorkingDirectoryDraft.ts";
import type { ProviderClient } from "../providers/ProviderClient.ts";
import { useModelOptions } from "../providers/models/useModelOptions.ts";
import {
  ProviderSettings,
  type ProviderCredentialAction,
} from "../providers/settings/ProviderSettings.tsx";
import {
  credentialState,
  providerReady,
  signInPending,
} from "../providers/settings/connections/ProviderConnectionStatus.ts";
import { useProviderSettings } from "../providers/settings/useProviderSettings.ts";
import { SetupModels } from "./SetupModels.tsx";
import {
  missingSetupStep,
  nextSetupStep,
  setupSteps,
  type SetupStatus,
  type SetupStep,
} from "./SetupSteps.ts";
import { SourceIgnorePicker } from "./SourceIgnorePicker.tsx";
import "../settings/settings.css";
import "./setup.css";

export type SetupState = "checking" | "required" | "complete";

const endpoint = new URL("/api/setup", window.location.href);
const titles = {
  directory: "Default working directory",
  provider: "Set up a provider",
  models: "Assign models",
  sources: "Sources",
};
const missingMessage = {
  directory: "Choose an existing working directory to continue.",
  provider: "No provider with available models.",
  models: "Add a model to each bucket to continue.",
};

// Fresh profiles configure Urd in a modal over the inert workspace.
export function SetupDialog({
  providerClient,
  state,
  onStateChange,
  profileConfigurationRevision = 0,
}: {
  providerClient: ProviderClient;
  state: SetupState;
  onStateChange(state: SetupState): void;
  profileConfigurationRevision?: number;
}) {
  const [status, setStatus] = useState<SetupStatus | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(true);
  const readSequence = useRef(0);
  const previousConfigurationRevision = useRef(profileConfigurationRevision);
  const read = useCallback(async () => {
    const sequence = ++readSequence.current;
    setLoading(true);
    setError(null);
    try {
      const current = await requestJson<SetupStatus>(endpoint, "GET");
      if (sequence !== readSequence.current) return;
      setStatus(current);
      onStateChange(current.required ? "required" : "complete");
    } catch {
      if (sequence === readSequence.current) setError("Setup status could not be loaded.");
    } finally {
      if (sequence === readSequence.current) setLoading(false);
    }
  }, [onStateChange]);
  useEffect(() => {
    void read();
  }, [read]);
  useEffect(() => {
    if (previousConfigurationRevision.current === profileConfigurationRevision) return;
    previousConfigurationRevision.current = profileConfigurationRevision;
    if (state !== "complete") void read();
  }, [profileConfigurationRevision, read, state]);
  if (state === "complete") return null;
  if (status)
    return (
      <Setup
        providerClient={providerClient}
        status={status}
        profileConfigurationRevision={profileConfigurationRevision}
        onComplete={() => onStateChange("complete")}
      />
    );
  if (!error) return null;
  return (
    <SetupModal title="Setup">
      <div class="setup-content">
        <p role="alert">{error}</p>
      </div>
      <footer class="setup-actions">
        <button class="setup-primary" type="button" onClick={() => void read()} disabled={loading}>
          Retry
        </button>
      </footer>
    </SetupModal>
  );
}

// Setup cannot be dismissed; it closes by unmounting once the server confirms completion.
function SetupModal({ title, children }: { title: string; children: ComponentChildren }) {
  const dialog = useRef<HTMLDialogElement>(null);
  const heading = useRef<HTMLHeadingElement>(null);
  const shownTitle = useRef(title);
  const titleId = useId();
  useEffect(() => {
    // Window listeners run after nested popovers handle Escape, then stop the dialog close request.
    const keepOpen = (event: KeyboardEvent) => {
      if (event.key === "Escape") event.preventDefault();
    };
    window.addEventListener("keydown", keepOpen);
    return () => window.removeEventListener("keydown", keepOpen);
  }, []);
  useLayoutEffect(() => {
    const opening = !dialog.current?.open;
    if (opening) dialog.current?.showModal();
    if (shownTitle.current === title && !(opening && title === titles.provider)) return;
    shownTitle.current = title;
    const providerHeading =
      title === titles.provider
        ? (dialog.current?.querySelector<HTMLElement>(".provider-settings-panel-heading h3") ??
          dialog.current?.querySelector<HTMLElement>(".provider-settings"))
        : null;
    (providerHeading ?? heading.current)?.focus();
  });
  const providerStep = title === titles.provider;
  return (
    <dialog
      ref={dialog}
      class="setup-dialog"
      aria-label={providerStep ? title : undefined}
      aria-labelledby={providerStep ? undefined : titleId}
      onCancel={(event) => event.preventDefault()}
      onClose={() => dialog.current?.showModal()}
    >
      {!providerStep && (
        <header class="setup-header">
          <h2 id={titleId} ref={heading} tabIndex={-1}>
            {title}
          </h2>
        </header>
      )}
      {children}
    </dialog>
  );
}

function SetupProgress({ current, total }: { current: number; total: number }) {
  return (
    <div
      class="setup-progress"
      role="progressbar"
      aria-label="Setup progress"
      aria-valuemin={1}
      aria-valuemax={total}
      aria-valuenow={current}
      aria-valuetext={`Step ${current} of ${total}`}
    >
      <span class="setup-progress-count">
        {current} of {total}
      </span>
      <div class="setup-progress-segments" aria-hidden="true">
        {setupSteps.map((step, index) => (
          <span
            key={step}
            class={index + 1 === current ? "current" : index + 1 < current ? "previous" : ""}
          />
        ))}
      </div>
    </div>
  );
}

function Setup({
  providerClient,
  status,
  profileConfigurationRevision,
  onComplete,
}: {
  providerClient: ProviderClient;
  status: SetupStatus;
  profileConfigurationRevision: number;
  onComplete(): void;
}) {
  const [step, setStep] = useState<SetupStep>(() => missingSetupStep(status) ?? "sources");
  const index = setupSteps.indexOf(step);
  const [validated, setValidated] = useState(status);
  const [editModels, setEditModels] = useState(status.bucketsConfigured);
  const [busy, setBusy] = useState(false);
  const [pickerBusy, setPickerBusy] = useState(false);
  const [suggestionsBusy, setSuggestionsBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const savedFolderAwaitingCheck = useRef<string | null>(null);
  const expectedWorkingDirectoryLoaded = useRef(false);
  const directoryDraft = useWorkingDirectoryDraft();
  const preferenceClient = useMemo(() => new PreferencesClient(new URL(window.location.href)), []);
  const preferences = usePreferences(preferenceClient);
  const refreshPreferences = preferences.refresh;
  const models = useModelOptions(providerClient);
  const refreshProviderOptions = models.providersChanged;
  const previousConfigurationRevision = useRef(profileConfigurationRevision);
  if (preferences.loaded && !expectedWorkingDirectoryLoaded.current) {
    directoryDraft.setExpected(preferences.preferences?.savedWorkingDirectory ?? null);
    expectedWorkingDirectoryLoaded.current = true;
  }
  const providers = useProviderSettings(
    providerClient,
    true,
    refreshProviderOptions,
    step === "provider",
    models.providerReady,
    refreshPreferences,
    false, // The model step owns the offer during onboarding.
    profileConfigurationRevision,
  );
  useEffect(() => {
    if (previousConfigurationRevision.current === profileConfigurationRevision) return;
    previousConfigurationRevision.current = profileConfigurationRevision;
    void refreshPreferences();
    refreshProviderOptions();
  }, [profileConfigurationRevision, refreshPreferences, refreshProviderOptions]);
  const readyProvider = providers.connections.some((connection) => {
    const signIn = providers.signIns[connection.id];
    if (signIn && signInPending(signIn)) return false;
    if (providers.errors[`credentials:${connection.id}`]) return false;
    if (!providerReady(connection, providers.credentials[connection.id])) return false;
    return (
      !!providers.catalogs[connection.id]?.models.length ||
      models.options.some(({ selection }) => selection.connection.id === connection.id)
    );
  });
  const connectedProvider = providers.connections.some((connection) => {
    const credential = credentialState(connection, providers.credentials[connection.id]);
    return credential === "connected" || credential === "noAuthentication";
  });
  const awaitingModels = step === "provider" && connectedProvider && !readyProvider;
  const providerReadFailed =
    !!providers.errors.connections ||
    providers.connections.some(
      (connection) =>
        connection.authentication !== "none" && !!providers.errors[`credentials:${connection.id}`],
    );
  const next = async () => {
    if (busy) return;
    setBusy(true);
    setError(null);
    try {
      const current = await requestJson<SetupStatus>(endpoint, "GET");
      setValidated(current);
      savedFolderAwaitingCheck.current = null;
      if (!current.required) {
        onComplete();
        return;
      }
      const following = nextSetupStep(step, current);
      if (following) {
        if (following !== "sources" && setupSteps.indexOf(following) <= index) {
          if (following === "models") setEditModels(true);
          setError(missingMessage[following]);
        }
        setStep(following);
        return;
      }
      const result = await requestJson<SetupStatus>(
        new URL("/api/setup/complete", endpoint),
        "POST",
        {},
      );
      if (result.required) {
        setError("Setup could not be confirmed. Try again.");
        return;
      }
      onComplete();
    } catch {
      setError(
        step === "sources"
          ? "Setup could not be confirmed. Try again."
          : "Setup status could not be loaded. Try again.",
      );
    } finally {
      setBusy(false);
    }
  };
  const progress = { current: index + 1, total: setupSteps.length };
  if (step === "directory") {
    const directoryError = error ?? preferences.errorFor("workingDirectory");
    return (
      <SetupModal title={titles.directory}>
        <FolderPicker
          inline
          footerStart={<SetupProgress current={progress.current} total={progress.total} />}
          initialPath={
            validated.workingDirectoryConfigured
              ? (preferences.preferences?.workingDirectory ?? null)
              : null
          }
          busy={busy || preferences.pending || preferences.loading || !preferences.loaded}
          feedback={
            directoryError && (
              <>
                <p role="alert">{directoryError}</p>
                <WorkingDirectoryConflict
                  state={preferences}
                  onReview={() => {
                    directoryDraft.setExpected(
                      preferences.preferences?.savedWorkingDirectory ?? null,
                    );
                    preferences.clearError();
                  }}
                />
              </>
            )
          }
          onDraftChange={() => {
            setError(null);
            if (!preferences.conflictFor("workingDirectory")) preferences.clearError();
          }}
          onChoose={async (path) => {
            if (savedFolderAwaitingCheck.current !== path) {
              savedFolderAwaitingCheck.current = null;
              if (!(await preferences.saveWorkingDirectory(path, directoryDraft.expected())))
                return false;
              directoryDraft.setExpected(path);
              savedFolderAwaitingCheck.current = path;
            }
            await next();
            return true;
          }}
        />
      </SetupModal>
    );
  }

  // The server validates each step again; this only avoids offering an action that must fail.
  const canContinue = {
    provider: readyProvider && !providers.uncertain && !providers.errors.connections,
    models: areModelBucketsConfigured(preferences.preferences?.modelChoices),
    sources: true,
  }[step];
  const layout = (
    providerContent: ComponentChildren,
    credentialAction: ProviderCredentialAction | null,
  ) => (
    <SetupModal title={titles[step]}>
      <div class={`setup-content${step === "provider" ? " setup-content-provider" : ""}`}>
        {providerContent}
        {awaitingModels && (models.loading || models.refreshing) && (
          <p role="status" class="provider-settings-secondary">
            {models.refreshing ? "Refreshing models…" : "Loading models…"}
          </p>
        )}
        {awaitingModels && !models.loading && !models.refreshing && (
          <p role="status" class="provider-settings-secondary">
            {models.error ? "Could not load models." : "No models available yet."}
          </p>
        )}
        {step === "provider" && providerReadFailed && !canContinue && (
          <button
            type="button"
            disabled={providers.reading}
            onClick={() => void providers.actions.read()}
          >
            Retry provider status
          </button>
        )}
        {step === "models" && (
          <PreferencesContext.Provider value={preferences}>
            <SetupModels
              client={providerClient}
              state={preferences}
              catalogLoading={models.loading || models.refreshing}
              editing={editModels}
              onEdit={() => setEditModels(true)}
              onSaved={next}
              onBusyChange={setSuggestionsBusy}
            />
          </PreferencesContext.Provider>
        )}
        {step === "sources" && (
          <SourceIgnorePicker
            onBusyChange={setPickerBusy}
            profileConfigurationRevision={profileConfigurationRevision}
          />
        )}
      </div>
      {error && (
        <p class="setup-error" role="alert">
          {error}
        </p>
      )}
      <footer class="setup-actions">
        <SetupProgress current={progress.current} total={progress.total} />
        <div class="setup-navigation">
          {index > 0 && (
            <button
              type="button"
              disabled={busy || pickerBusy || suggestionsBusy}
              onClick={() => {
                setError(null);
                setStep(setupSteps[index - 1]!);
              }}
            >
              Back
            </button>
          )}
          {step === "sources" && (
            <button type="button" disabled={busy || pickerBusy} onClick={() => void next()}>
              Skip
            </button>
          )}
          <button
            class="setup-primary"
            type="button"
            ref={credentialAction?.ref ?? null}
            disabled={
              credentialAction
                ? credentialAction.disabled
                : !canContinue ||
                  busy ||
                  pickerBusy ||
                  suggestionsBusy ||
                  preferences.pending ||
                  providers.pending !== null
            }
            onClick={credentialAction ? credentialAction.onClick : () => void next()}
          >
            {credentialAction
              ? "Continue without secure storage"
              : busy
                ? "Checking…"
                : step === "sources"
                  ? "Finish"
                  : "Next"}
          </button>
        </div>
      </footer>
    </SetupModal>
  );
  return step === "provider" ? (
    <ProviderSettings
      state={providers}
      initialScreen={validated.providerConfigured ? "overview" : "chooser"}
      onboarding
      renderLayout={layout}
    />
  ) : (
    layout(null, null)
  );
}
