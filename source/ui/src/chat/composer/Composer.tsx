import "../../controls/selector.css";
import type { ComponentChildren, RefObject, TargetedKeyboardEvent } from "preact";
import { useCallback, useMemo, useRef } from "preact/hooks";
import { useTextComposition } from "../../controls/input/useTextComposition.ts";
import { Icon } from "../../controls/Icon.tsx";
import { usesTouchInput, restoreTextFocus } from "../../controls/input/TouchInput.ts";
import { ComposerAction, type ComposerButton, type ComposerRun } from "./ComposerAction.tsx";
import { composerSubmissionState } from "./ComposerSubmission.ts";
import { ModelPicker } from "../../providers/models/ModelPicker.tsx";
import type { ModelPickerOption } from "../../providers/models/ModelPicker.tsx";
import type { LlmSelection } from "../../providers/LlmSelection.ts";
import type { ReasoningEffort } from "../../providers/models/ReasoningEfforts.ts";
import type { SessionClient } from "../../sessions/SessionClient.ts";
import { ComposerControls } from "./ComposerControls.tsx";
import { ComposerEdge } from "./ComposerEdge.tsx";
import { ReasoningPicker } from "./ReasoningPicker.tsx";
import { useComposerSizing } from "./useComposerSizing.ts";

interface ComposerProps {
  input: RefObject<HTMLTextAreaElement | null>;
  text: string;
  hasImages: boolean;
  imagePreviews: ComponentChildren;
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
  run?: ComposerRun;
  queueDraft?: boolean;
  canStop: boolean;
  startInterruptKey?: string | undefined;
  activityEnabled?: boolean;
  activityClient?: SessionClient | null;
  activitySessionId?: string | null;
  starting?: boolean;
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
  run,
  queueDraft = false,
  canStop,
  startInterruptKey,
  activityEnabled = true,
  activityClient = null,
  activitySessionId = null,
  starting = Boolean(startInterruptKey),
  onSend,
  onContinue,
  onStop,
  browserLauncher,
  subagentProviders,
  indicators,
}: ComposerProps) {
  const focusInput = useCallback(() => restoreTextFocus(input.current), [input]);
  const { isComposing, ...compositionEvents } = useTextComposition();
  const shiftEnter = useRef(false);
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
  const stopping = run?.status === "stopping";
  const locked = selectionLocked || (run?.working && !run.manualCompaction) || stopping || starting;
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
  function submit(event?: MouseEvent) {
    if (usesTouchInput(event)) input.current?.blur();
    if (submission.action === "send") onSend();
    else if (submission.action === "continue") onContinue();
  }

  // Enter can queue a message while the button still targets the current run.
  function primaryButton(): ComposerButton {
    const activeState = run?.backgroundWork && !stopping ? "background" : "working";
    if (startInterruptKey) {
      const state = !canStop ? "stopping" : run?.working ? activeState : "starting";
      return { state, action: canStop ? "stop" : null, label: canStop ? "Stop" : "Stopping…" };
    }
    if (run?.pendingResumeOperationId)
      return { state: activeState, action: canStop ? "stop" : null, label: "Stop" };
    if (run?.resumeCheckpoint)
      return { state: "idle", action: canContinue ? "continue" : null, label: "Resume" };
    if (stopping) return { state: "stopping", action: null, label: "Stopping…" };
    if (run?.working)
      return { state: activeState, action: canStop && !starting ? "stop" : null, label: "Stop" };
    if (starting) return { state: "starting", action: null, label: "Starting…" };
    return { state: "idle", action: submission.action, label: submissionLabel };
  }
  const button = primaryButton();
  const onActivate =
    button.action === "stop" ? onStop : button.action === "continue" ? onContinue : submit;

  useComposerSizing(input, text);

  function send(event: TargetedKeyboardEvent<HTMLTextAreaElement>) {
    if (event.key !== "Enter") return;
    shiftEnter.current = event.shiftKey;
    if (event.shiftKey || isComposing(event)) return;
    event.preventDefault();
    // Answering a question can return focus here before Enter is released.
    if (!event.repeat && canSubmit) submit();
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
      <ComposerEdge launcher={Boolean(browserLauncher)} />
      {browserLauncher && <div class="browser-launcher-slot">{browserLauncher}</div>}
      {imagePreviews}
      <textarea
        class="composer-input"
        ref={input}
        aria-label="Message"
        enterkeyhint="send"
        placeholder="Ask Urd"
        rows={1}
        value={text}
        readOnly={readOnly}
        onInput={(event) => onTextChange(event.currentTarget.value)}
        onKeyDown={send}
        onKeyUp={() => {
          shiftEnter.current = false;
        }}
        onBeforeInput={(event) => {
          // Some software keyboards request a line break without an Enter keydown.
          if (event.inputType !== "insertLineBreak" || !event.cancelable) return;
          if (shiftEnter.current || isComposing(event) || !usesTouchInput()) return;
          event.preventDefault();
          if (canSubmit) submit();
        }}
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
              {...button}
              run={run}
              startInterruptKey={startInterruptKey}
              activityEnabled={activityEnabled}
              activityClient={activityClient}
              activitySessionId={activitySessionId}
              hint={
                configurationPending ? (
                  "Saving model settings…"
                ) : (
                  <>
                    {run?.resumeCheckpoint ? "Resume" : submissionLabel}
                    {!run?.resumeCheckpoint && (
                      <>
                        {" "}
                        <kbd>Enter</kbd>
                      </>
                    )}
                  </>
                )
              }
              onActivate={onActivate}
            />
          </>
        }
      />
    </form>
  );
}
