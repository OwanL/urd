import "../../controls/selector.css";
import type { ComponentChildren, RefObject, TargetedKeyboardEvent } from "preact";
import { useCallback, useMemo } from "preact/hooks";
import { useTextComposition } from "../useTextComposition.ts";
import { Icon } from "../../controls/Icon.tsx";
import { ComposerAction, type ComposerActionState } from "./ComposerAction.tsx";
import { composerSubmissionState } from "./ComposerSubmission.ts";
import { ModelPicker } from "../../providers/models/ModelPicker.tsx";
import type { ModelPickerOption } from "../../providers/models/ModelPicker.tsx";
import type { LlmSelection } from "../../providers/LlmSelection.ts";
import type { ReasoningEffort } from "../../providers/models/ReasoningEfforts.ts";
import type { SessionClient } from "../../sessions/SessionClient.ts";
import type { BackgroundTools } from "../../sessions/SessionSnapshot.ts";
import { ComposerControls } from "./ComposerControls.tsx";
import { ReasoningPicker } from "./ReasoningPicker.tsx";
import { useComposerSizing } from "./useComposerSizing.ts";

interface ComposerProps {
  input: RefObject<HTMLTextAreaElement | null>;
  text: string;
  hasImages: boolean;
  imagePreviews: ComponentChildren;
  submissionNotice?: string | null | undefined;
  onTextChange: (text: string) => void;
  readOnly?: boolean;
  models: readonly ModelPickerOption[];
  modelKey: string | null;
  modelLabel: string;
  onModelChange: (key: string) => void;
  hasProviders: boolean | null;
  loadingModels: boolean;
  refreshingModels: boolean;
  modelsError: string | null;
  onRetryModels?: (() => void) | undefined;
  onSetUpProvider: () => void;
  modelBinding?: LlmSelection | null;
  reasoningEffort: string | null;
  reasoningOptions: readonly ReasoningEffort[];
  onReasoningChange: (effort: ReasoningEffort) => void;
  selectionLocked: boolean;
  configurationPending: boolean;
  canSend: boolean;
  canContinue: boolean;
  continuationAvailable: boolean;
  working: boolean;
  manualCompaction?: boolean;
  queueDraft?: boolean;
  stopping: boolean;
  canStop: boolean;
  startInterruptKey?: string | undefined;
  executionId?: string | null;
  resumeCheckpoint?: boolean;
  pendingResumeOperationId?: string | null;
  activeResumeOperationId?: string | null;
  interruptId?: string | null;
  activityEnabled?: boolean;
  activityClient?: SessionClient | null;
  activitySessionId?: string | null;
  starting?: boolean;
  backgroundWork?: boolean;
  backgroundTools?: BackgroundTools | null;
  onSend: () => void;
  onContinue: () => void;
  onStop: () => void;
  browserLauncher?: ComponentChildren;
  subagentProviders?: ComponentChildren;
  indicators?: ComponentChildren;
}

export function Composer({
  input,
  text,
  hasImages,
  imagePreviews,
  submissionNotice,
  onTextChange,
  readOnly = false,
  models,
  modelKey,
  modelLabel,
  onModelChange,
  hasProviders,
  loadingModels,
  refreshingModels,
  modelsError,
  onRetryModels,
  onSetUpProvider,
  modelBinding,
  reasoningEffort,
  reasoningOptions,
  onReasoningChange,
  selectionLocked,
  configurationPending,
  canSend,
  canContinue,
  continuationAvailable,
  working,
  manualCompaction = false,
  queueDraft = manualCompaction,
  stopping,
  canStop,
  startInterruptKey,
  executionId = null,
  resumeCheckpoint = false,
  pendingResumeOperationId = null,
  activeResumeOperationId = null,
  interruptId = null,
  activityEnabled = true,
  activityClient = null,
  activitySessionId = null,
  starting = false,
  backgroundWork = false,
  backgroundTools = null,
  onSend,
  onContinue,
  onStop,
  browserLauncher,
  subagentProviders,
  indicators,
}: ComposerProps) {
  const focusInput = useCallback(() => input.current?.focus({ preventScroll: true }), [input]);
  const { isComposing, ...compositionEvents } = useTextComposition();
  // Close an open effort menu if the session, model or saved provider binding changes.
  const reasoningKey = useMemo(
    () =>
      JSON.stringify([
        activitySessionId,
        modelKey,
        modelBinding?.connection,
        modelBinding?.modelApi,
      ]),
    [activitySessionId, modelKey, modelBinding],
  );
  const locked = selectionLocked || (working && !manualCompaction) || stopping || starting;
  const submission = composerSubmissionState(
    text,
    canSend,
    canContinue,
    continuationAvailable,
    hasImages,
  );
  const canSubmit =
    submission.action !== null &&
    ((!stopping && !starting) || (queueDraft && submission.action === "send"));
  const submissionLabel =
    queueDraft && submission.label === "Send" ? "Queue message" : submission.label;
  // The start can remain the interrupt target even after the agent parks.
  const activeState = backgroundWork && !stopping ? "background" : "working";
  let actionState: ComposerActionState = "idle";
  if (startInterruptKey) actionState = !canStop ? "stopping" : working ? activeState : "starting";
  else if (pendingResumeOperationId) actionState = activeState;
  else if (resumeCheckpoint) actionState = "idle";
  else if (stopping) actionState = "stopping";
  else if (working) actionState = activeState;
  else if (starting) actionState = "starting";
  const action =
    startInterruptKey || pendingResumeOperationId
      ? canStop
        ? "stop"
        : null
      : resumeCheckpoint
        ? canContinue
          ? "continue"
          : null
        : actionState === "idle"
          ? submission.action
          : working && canStop && !stopping && !starting
            ? "stop"
            : null;
  const actionLabel =
    action === "stop"
      ? "Stop"
      : resumeCheckpoint && !pendingResumeOperationId && !startInterruptKey
        ? "Resume"
        : {
            idle: submissionLabel,
            starting: "Starting…",
            working: "Stop",
            background: "Stop",
            stopping: "Stopping…",
          }[actionState];
  function submit() {
    if (submission.action === "send") onSend();
    else if (submission.action === "continue") onContinue();
  }

  useComposerSizing(input, text);

  function send(event: TargetedKeyboardEvent<HTMLTextAreaElement>) {
    if (event.key !== "Enter" || event.shiftKey || isComposing(event)) return;
    event.preventDefault();
    if (canSubmit) submit();
  }

  return (
    <form
      class="composer"
      aria-label="Message composer"
      onSubmit={(event) => {
        event.preventDefault();
        if (canSubmit) submit();
      }}
    >
      {browserLauncher && <div class="browser-launcher-slot">{browserLauncher}</div>}
      {submissionNotice !== undefined && (
        <div class="composer-submission-notice" role="status" data-transcript-send-ack>
          {submissionNotice}
        </div>
      )}
      {imagePreviews}
      <textarea
        class="composer-input"
        ref={input}
        aria-label="Message"
        placeholder="Ask Urd"
        rows={1}
        value={text}
        readOnly={readOnly}
        onInput={(event) => onTextChange(event.currentTarget.value)}
        onKeyDown={send}
        {...compositionEvents}
      />
      <ComposerControls
        selectionLayoutKey={`${modelLabel}:${reasoningEffort}:${hasProviders}`}
        focusFallback={focusInput}
        indicators={indicators}
        selections={
          <>
            {hasProviders === false ? (
              <button
                class="selector composer-add-provider"
                type="button"
                disabled={locked}
                onClick={onSetUpProvider}
              >
                <Icon name="plus" />
                <span>Add provider</span>
              </button>
            ) : (
              <ModelPicker
                models={models}
                modelKey={modelKey}
                modelLabel={modelLabel}
                onModelChange={onModelChange}
                loadingModels={loadingModels}
                refreshingModels={refreshingModels}
                modelsError={modelsError}
                onRetryModels={onRetryModels}
                modelNameOnly
                disabled={locked}
              />
            )}
            {hasProviders !== false && reasoningOptions.length > 0 && (
              <>
                <span class="composer-selection-separator" aria-hidden="true">
                  ·
                </span>
                <ReasoningPicker
                  key={reasoningKey}
                  effort={reasoningEffort}
                  options={reasoningOptions}
                  onChange={onReasoningChange}
                  showTooltip={false}
                  disabled={locked || !modelKey}
                />
              </>
            )}
            {subagentProviders}
          </>
        }
        actions={
          <>
            <ComposerAction
              state={actionState}
              action={action}
              executionId={executionId}
              startInterruptKey={startInterruptKey}
              interruptId={interruptId}
              pendingResumeOperationId={pendingResumeOperationId}
              activeResumeOperationId={activeResumeOperationId}
              label={actionLabel}
              activityEnabled={activityEnabled}
              activityClient={activityClient}
              activitySessionId={activitySessionId}
              backgroundTools={backgroundTools}
              hint={
                configurationPending ? (
                  "Saving model settings…"
                ) : (
                  <>
                    {resumeCheckpoint ? "Resume" : submissionLabel}
                    {!resumeCheckpoint && (
                      <>
                        {" "}
                        <kbd>Enter</kbd>
                      </>
                    )}
                  </>
                )
              }
              onActivate={action === "stop" ? onStop : resumeCheckpoint ? onContinue : submit}
            />
          </>
        }
      />
    </form>
  );
}
