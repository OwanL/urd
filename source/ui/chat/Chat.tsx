import type { ComponentChildren } from "preact";
import { useCallback, useLayoutEffect, useMemo, useRef, useState } from "preact/hooks";
import { MessageEditingContext, InlineMessageEditor } from "./message-editing/EditableMessage.tsx";
import type { MessageEditing } from "./message-editing/MessageEditing.ts";
import { Composer } from "./composer/Composer.tsx";
import { SubagentProviderControl } from "./composer/SubagentProviderControl.tsx";
import { SessionIndicators } from "./composer/SessionIndicators.tsx";
import { usePromptCache } from "./composer/usePromptCache.ts";
import { sameContextModel, type LlmSelection } from "../providers/LlmSelection.ts";
import type { SessionClient } from "../sessions/SessionClient.ts";
import type { SessionSnapshot } from "../sessions/SessionSnapshot.ts";
import { preferenceSaveBlocks } from "../preferences/usePreferences.ts";
import type { PreferencesState } from "../preferences/usePreferences.ts";
import type { ProviderClient } from "../providers/ProviderClient.ts";
import type { ProviderHealth } from "../providers/ProviderHealth.ts";
import { providerWaitRows } from "./ProviderWaitPresentation.ts";
import { PendingInputQueue } from "./PendingInputQueue.tsx";
import { deriveChatStatus, rateLimitRetryTime } from "./ChatStatus.ts";
import { ChatStatusDisplay } from "./ChatStatusDisplay.tsx";
import { EmptyChatOverview } from "./EmptyChatOverview.tsx";
import { PendingResponseStatus } from "./prepass/PrepassRows.tsx";
import type { ResponseStatusContext } from "./prepass/PrepassRows.tsx";
import { unanchoredPrepass, uniqueModelNames } from "./prepass/PrepassPresentation.ts";
import { compactionBlocksSend, compactionStatus } from "./ChatCommands.ts";
import type { ChatCommands, ChatStopState } from "./ChatCommands.ts";
import { isRunningManualCompaction, type ChatState } from "./ChatState.ts";
import type { ModelOptionsState } from "../providers/models/useModelOptions.ts";
import { selectModelOption } from "../providers/models/ModelOptions.ts";
import {
  preferredReasoningEffort,
  reasoningEffortOptions,
} from "../providers/models/ReasoningEfforts.ts";
import type { TranscriptEntryDescriptor, UserImage } from "../sessions/transcript/Messages.ts";
import { DraftImagePreviews } from "./user-images/DraftImagePreviews.tsx";
import {
  imageLimitError,
  imageModelError,
  maxUserImages,
  pasteTarget,
  pastedImages,
} from "./user-images/ImagePaste.ts";
import { useImageUploads } from "./user-images/useImageUploads.ts";
import { UserQuestions } from "./ask-user/UserQuestions.tsx";
import { BrowserViewer } from "./browser/BrowserViewer.tsx";
import { useTranscriptPane } from "./transcript/useTranscriptPane.ts";
import type { TranscriptSync } from "../sessions/transcript/TranscriptSync.ts";
import { TranscriptViewport } from "./transcript/TranscriptViewport.tsx";
import "./chat.css";

interface ChatProps {
  client: SessionClient;
  providerClient: ProviderClient;
  sessionId: string;
  active?: boolean;
  onComposerMount?(id: string, input: HTMLTextAreaElement | null): void;
  pasteEnabled: boolean;
  onUploadsPendingChange(id: string, pending: boolean): void;
  sync: TranscriptSync;
  staging?: boolean;
  held?: boolean;
  transcriptPaused?: boolean;
  onTranscriptReady?(sessionId: string): void;
  onTranscriptSend?(sessionId: string): void;
  onSendAccepted?(sessionId: string): void;
  onTranscriptNavigate?(): boolean;
  chat: ChatState;
  defaultSelection: LlmSelection | null;
  commands: ChatCommands;
  messageEditing: MessageEditing;
  stop: ChatStopState | undefined;
  checking: boolean;
  checkingContinuation: boolean;
  models: ModelOptionsState;
  preferences: PreferencesState;
  connected: boolean;
  unavailable: boolean;
  closing: boolean;
  providerHealth: readonly ProviderHealth[];
  canPersist: boolean;
  refresh: number;
  browserRefresh: number;
  questionsNotice: string | null;
  provisioning: string | null;
  onRefresh(): void;
  onSetUpProvider(): void;
  onChooseModels(): void;
  editDraft(id: string, text: string): boolean;
  appendDraftImage(id: string, image: UserImage): boolean;
  removeDraftImage(id: string, imageId: string): boolean;
  selectModel(id: string, selection: LlmSelection): boolean;
}

export function Chat({
  client,
  providerClient,
  sessionId,
  active = true,
  onComposerMount,
  pasteEnabled,
  onUploadsPendingChange,
  sync,
  staging = false,
  held = false,
  transcriptPaused = false,
  onTranscriptReady,
  onTranscriptSend,
  onSendAccepted,
  onTranscriptNavigate,
  chat,
  defaultSelection,
  commands,
  messageEditing,
  stop,
  checking,
  checkingContinuation,
  models,
  preferences,
  connected,
  unavailable,
  closing,
  providerHealth,
  canPersist,
  refresh,
  browserRefresh,
  questionsNotice,
  provisioning,
  onRefresh,
  onSetUpProvider,
  onChooseModels,
  editDraft,
  appendDraftImage,
  removeDraftImage,
  selectModel,
}: ChatProps) {
  const ready = connected && !unavailable && !closing;
  const savingSubagentProviders = commands.status.savingSubagentProviders.has(sessionId);
  const executionSettingsSaving =
    savingSubagentProviders || preferenceSaveBlocks(preferences.pendingFor, "execute");
  const subagentProviderError = commands.status.subagentProviderError;
  const observeSnapshot = useCallback(
    (snapshot: SessionSnapshot, knownWhenRead: string | null, readOrder?: number) =>
      commands.observeSnapshot(snapshot, knownWhenRead, readOrder),
    [commands],
  );
  const {
    view: live,
    incoming,
    ...pane
  } = useTranscriptPane(sync, sessionId, staging, onTranscriptReady);
  const visible = !transcriptPaused;
  const confirmed = ready && visible && live.sessionFacts === "confirmed" ? live.ready : null;
  const heldFacts =
    ready && visible && active && held && live.sessionFacts === "held" ? live.ready : null;
  const facts = confirmed ?? heldFacts;
  // Commands and input placement still observe only the current, applied watch.
  const observed = live.current ? confirmed : null;
  const notice = facts?.snapshotNotice ?? null;
  const questionCursor = facts?.questionsNotice ?? questionsNotice;
  const refreshSession = () => {
    onRefresh();
    sync.refresh(sessionId);
  };
  const acceptSnapshot = () => sync.refresh(sessionId);
  const appliedSnapshot = observed?.snapshot;
  const appliedSnapshotOrder = observed?.snapshotOrder;
  const snapshot = appliedSnapshot ?? heldFacts?.snapshot ?? null;
  const indicatorSnapshot = facts?.snapshot ?? null;
  useLayoutEffect(() => {
    if (appliedSnapshot) observeSnapshot(appliedSnapshot, null, appliedSnapshotOrder);
  }, [appliedSnapshot, appliedSnapshotOrder, observeSnapshot]);
  const [localSubmission, setLocalSubmission] = useState<string | null>(null);
  const [paintedSubmission, setPaintedSubmission] = useState<string | null>(null);
  const ackMaySettle = localSubmission === paintedSubmission;
  // A loopback receipt/placement can arrive before the first paint. Keep feedback beside
  // this composer for at least that paint, even if the transcript already knows the input.
  useLayoutEffect(() => {
    if (localSubmission === null) return;
    let painted = 0;
    const nextPaint = requestAnimationFrame(() => {
      painted = requestAnimationFrame(() => setPaintedSubmission(localSubmission));
    });
    return () => {
      cancelAnimationFrame(nextPaint);
      cancelAnimationFrame(painted);
    };
  }, [localSubmission]);
  const placed =
    localSubmission !== null &&
    (observed?.placedInputIds.includes(localSubmission) ||
      observed?.window?.rows.some(
        ({ entry }) => entry.entry.kind === "user" && entry.entry.entryId === localSubmission,
      ));
  useLayoutEffect(() => {
    if ((placed && ackMaySettle) || (chat.error && !chat.pending)) setLocalSubmission(null);
  }, [placed, ackMaySettle, chat.error, chat.pending]);
  const acknowledged =
    localSubmission !== null &&
    !chat.error &&
    (!ackMaySettle ||
      (!placed &&
        !appliedSnapshot?.pendingInputs.some((input) => input.submissionId === localSubmission)));
  const [browserRequest, setBrowserRequest] = useState<{
    ownerId: string;
    sequence: number;
  } | null>(null);
  const [browserOwners, setBrowserOwners] = useState<readonly string[]>([]);
  const [workingDirectoryLocked, setWorkingDirectoryLocked] = useState(false);
  const [workingDirectoryNotice, setWorkingDirectoryNotice] = useState<string | null>(null);
  const workingDirectoryGate = useRef(false);
  const composerInput = useRef<HTMLTextAreaElement>(null);
  useLayoutEffect(() => {
    if (active) onComposerMount?.(sessionId, composerInput.current);
  }, [active, onComposerMount, sessionId]);
  const questionPanel = useRef<HTMLElement>(null);
  const questionTray = useRef<HTMLDivElement>(null);
  const [hasQuestion, setHasQuestion] = useState(false);
  const panel = useRef<HTMLElement>(null);
  const editTarget = chat.messageEdit?.target ?? null;
  const composerUploads = useImageUploads(sessionId, sessionId, chat.draftImages, (image) =>
    appendDraftImage(sessionId, image),
  );
  const editUploads = useImageUploads(
    sessionId,
    editTarget,
    chat.messageEdit?.images ?? [],
    (image, target) => (target ? messageEditing.appendImage(sessionId, target, image) : false),
  );
  const uploadsPending = composerUploads.images.length > 0 || editUploads.images.length > 0;
  useLayoutEffect(() => {
    if (!uploadsPending) return;
    onUploadsPendingChange(sessionId, true);
    return () => onUploadsPendingChange(sessionId, false);
  }, [sessionId, uploadsPending, onUploadsPendingChange]);
  const readPaste = useRef<(event: ClipboardEvent) => void>(() => {});
  readPaste.current = (event) => {
    if (event.defaultPrevented || !canPersist || closing || unavailable || panel.current?.hidden)
      return;
    const input = composerInput.current;
    const target = pasteTarget(event.composedPath(), input);
    if (target === "other") return;
    if (
      target instanceof HTMLTextAreaElement &&
      (!panel.current?.contains(target) || chat.messageEdit?.status !== "editing")
    )
      return;
    const images = pastedImages(event.clipboardData);
    if (!images.length) return;
    event.preventDefault();
    if (target instanceof HTMLTextAreaElement) {
      editUploads.paste(images, chat.messageEdit?.images ?? []);
    } else {
      if (document.activeElement !== input) input?.focus({ preventScroll: true });
      composerUploads.paste(images, chat.draftImages);
    }
  };
  useLayoutEffect(() => {
    if (!active || !pasteEnabled) return;
    const paste = (event: ClipboardEvent) => readPaste.current(event);
    window.addEventListener("paste", paste);
    return () => window.removeEventListener("paste", paste);
  }, [active, pasteEnabled]);
  const updateWorkingDirectoryGate = useCallback((locked: boolean, message: string | null) => {
    workingDirectoryGate.current = locked;
    setWorkingDirectoryLocked(locked);
    setWorkingDirectoryNotice(message);
  }, []);
  // Workspace passes handler props as fresh closures on every render, and they reach
  // response-status contexts inside the transcript; routing through the latest ref
  // keeps those context objects reference-stable across draft-only updates.
  const chooseModelsRef = useRef(onChooseModels);
  chooseModelsRef.current = onChooseModels;
  const chooseModels = useCallback(() => chooseModelsRef.current(), []);
  const pendingInputRemoval = commands.hasPendingInputRemoval(sessionId);
  const compaction = commands.status.compactions[sessionId];
  const compactionPending =
    compaction?.phase === "starting" || (compaction?.phase === "observing" && !compaction.queued);
  const currentCompactionStatus = compactionStatus(indicatorSnapshot, compaction);
  const statusContext: ResponseStatusContext = useMemo(
    () => ({
      client,
      sessionId,
      modelNames: uniqueModelNames(
        models.options.map((option) => ({
          modelId: option.selection.modelId,
          modelLabel: option.modelLabel,
        })),
      ),
      visible: visible && notice !== null,
      onChooseModels: chooseModels,
    }),
    [client, sessionId, models.options, visible, notice, chooseModels],
  );
  const pendingResponse = snapshot?.pendingResponse ?? null;
  const statusFor = (snapshot: SessionSnapshot | null) =>
    deriveChatStatus(
      chat,
      snapshot,
      stop,
      ready,
      canPersist,
      pendingInputRemoval || compactionBlocksSend(snapshot, compaction),
      defaultSelection,
      models.availableProviderIds,
    );
  const state = statusFor(snapshot);
  const indicatorState = indicatorSnapshot === snapshot ? state : statusFor(indicatorSnapshot);
  const usageBusy = indicatorState.active || chat.pending?.status === "sending";
  const usageRefresh = `${refresh}:${usageBusy ? "" : (notice ?? "")}`;
  const promptCache = usePromptCache(
    sessionId,
    active && visible && indicatorSnapshot?.sessionId === sessionId,
    `${usageRefresh}:${indicatorSnapshot?.historyRevision ?? ""}`,
  );
  const offerCompact = Boolean(
    active &&
    visible &&
    ready &&
    notice !== null &&
    indicatorSnapshot?.canCompact === true &&
    (!compaction || compaction.phase === "settled") &&
    canPersist &&
    indicatorState.selection &&
    !chat.pending &&
    !chat.pendingContinuation &&
    !chat.messageEdit &&
    !pendingInputRemoval &&
    !indicatorSnapshot.admissionFenced &&
    !indicatorSnapshot.stopRequested &&
    !stop &&
    !workingDirectoryLocked &&
    !executionSettingsSaving,
  );
  const offerCancel = Boolean(
    ready && indicatorSnapshot && !(compaction?.phase === "observing" && compaction.cancelling),
  );
  const showWorkingDirectory = Boolean(
    snapshot?.canChangeWorkingDirectory === true &&
    snapshot.unsettledExecutionId === null &&
    !chat.pending &&
    !chat.pendingContinuation &&
    !chat.knownExecutionId &&
    !pendingInputRemoval &&
    !compactionPending,
  );
  const selection = state.selection;
  const manualCompaction = indicatorState.active && isRunningManualCompaction(indicatorSnapshot);
  const contextSelection =
    indicatorState.active && isRunningManualCompaction(indicatorSnapshot)
      ? (indicatorSnapshot?.latestLlmSelection ?? null)
      : indicatorState.selection;
  const hasComposerImages = chat.draftImages.length > 0 || composerUploads.images.length > 0;
  const imageBlocked = hasComposerImages && selection?.supportsImages === false;
  const tooManyImages = chat.draftImages.length > maxUserImages;
  const sendingBlocked = imageBlocked || tooManyImages || composerUploads.images.length > 0;
  const paused = state.executionStatus === "paused";
  const composerSelection = state.selectedProviderUnavailable && !paused ? null : selection;
  const watching = active && visible && ready && notice !== null;
  const executionPaused = indicatorState.executionStatus === "paused";
  const retrying =
    watching &&
    (indicatorState.executionStatus === "running" ||
      indicatorState.executionStatus === "compacting");
  const providerWait =
    retrying || (watching && executionPaused)
      ? providerWaitRows(providerHealth, sessionId, Date.now())
      : [];
  // A confirmed same-session board remains valid for execution presentation and the
  // execution-fenced Stop command while its replacement viewport is being applied.
  const canStop =
    ready &&
    Boolean(indicatorSnapshot) &&
    indicatorState.active &&
    !indicatorSnapshot?.requiresRecovery;
  const stopRun = () => {
    if (indicatorSnapshot && canStop)
      void commands.stop(sessionId, indicatorSnapshot, indicatorState.stopId);
  };
  const stopPaused =
    executionPaused && canStop && !chat.pending && !chat.pendingContinuation
      ? () => {
          composerInput.current?.focus({ preventScroll: true });
          stopRun();
        }
      : undefined;
  const modelKey = composerSelection
    ? `${composerSelection.connection.id}/${composerSelection.modelId}`
    : null;
  const modelOption = models.options.find(({ key }) => key === modelKey);
  // A catalog refresh cannot give a frozen selection capabilities from a different API.
  const catalogEfforts =
    modelOption && sameContextModel(selection, modelOption.selection)
      ? modelOption.reasoningEfforts
      : undefined;
  const copilot = selection?.connection.route === "gitHubCopilot";
  const reasoningOptions = state.selectedProviderUnavailable
    ? []
    : (catalogEfforts ?? (copilot ? [] : reasoningEffortOptions));
  const reasoningEffort = preferredReasoningEffort(reasoningOptions, selection?.reasoningEffort);
  const error = chat.error || stop?.error;
  const canEdit = Boolean(
    ready &&
    canPersist &&
    snapshot &&
    !snapshot.admissionFenced &&
    !chat.pending &&
    !chat.pendingContinuation &&
    !pendingInputRemoval &&
    !compactionPending,
  );
  const editingContext = useMemo(
    () => ({
      controller: messageEditing,
      sessionId,
      draft: chat.messageEdit,
      uploads: editUploads,
      active,
      selection,
      canEdit,
    }),
    [messageEditing, sessionId, chat.messageEdit, editUploads, active, selection, canEdit],
  );
  function choose(next: LlmSelection) {
    if (!state.selectionLocked) selectModel(sessionId, next);
  }

  const renderPrepass = () =>
    snapshot?.pendingInputs.some((input) => input.isClaimed) || pendingResponse
      ? (entries: readonly TranscriptEntryDescriptor[]) => (
          <>
            <PendingInputQueue
              placement="preparing"
              client={client}
              sessionId={sessionId}
              snapshot={snapshot}
              commands={commands}
              ready={ready}
            />
            {snapshot && pendingResponse && (
              <PendingResponseStatus
                header={pendingResponse.header}
                preparation={unanchoredPrepass(
                  pendingResponse.preparation,
                  entries,
                  snapshot.historyRevision,
                )}
                context={statusContext}
                historyRevision={snapshot.historyRevision}
              />
            )}
          </>
        )
      : undefined;
  const renderEmptyState = () =>
    unavailable ? (
      <p>Session unavailable on this server.</p>
    ) : (showWorkingDirectory || workingDirectoryLocked) && snapshot ? (
      <EmptyChatOverview
        client={client}
        sessionId={sessionId}
        snapshot={snapshot}
        preferences={preferences}
        ready={ready}
        onGateChange={updateWorkingDirectoryGate}
        onSnapshot={acceptSnapshot}
        onRefresh={refreshSession}
        active={active}
        visible={visible}
        refresh={refresh}
      />
    ) : null;
  const renderPendingStatus = () => (
    <>
      <PendingInputQueue
        placement="queued"
        client={client}
        sessionId={sessionId}
        snapshot={snapshot}
        commands={commands}
        ready={ready}
      />
      <ChatStatusDisplay
        error={error}
        workingDirectoryNotice={workingDirectoryNotice}
        showWorkingDirectory={showWorkingDirectory}
        workingDirectoryLocked={workingDirectoryLocked}
        onRefresh={refreshSession}
        provisioning={provisioning}
        state={{ ...state, executionStatus: indicatorState.executionStatus }}
        settlementError={indicatorSnapshot?.lastSettlement?.error}
        providerWait={providerWait}
        pauses={executionPaused ? (indicatorSnapshot?.pauses ?? []) : []}
        canResume={state.canContinue && !workingDirectoryLocked && !executionSettingsSaving}
        onStopPaused={stopPaused}
        rateLimitRetryTime={
          retrying
            ? rateLimitRetryTime(
                indicatorState.executionStatus,
                indicatorSnapshot?.rateLimitRetryAt,
              )
            : null
        }
        continuationStatus={chat.pendingContinuation?.status ?? null}
        editStatus={
          chat.messageEdit?.submission
            ? { status: chat.messageEdit.status, error: chat.messageEdit.error }
            : null
        }
        checking={checking}
        checkingContinuation={checkingContinuation}
        canPersist={canPersist}
        executionSettingsSaving={executionSettingsSaving}
        onCheckReceipt={() => void commands.checkReceipt(sessionId)}
        onRetrySubmission={() => void commands.retryOriginalSubmission(sessionId)}
        onCheckContinuation={() => void commands.checkContinuationReceipt(sessionId)}
        onRetryContinuation={() => void commands.retryOriginalContinuation(sessionId)}
        onCheckEdit={() => void messageEditing.reconcile(sessionId)}
        onRetryEdit={() => void messageEditing.reconcile(sessionId, true)}
      />
    </>
  );

  const renderChat = (browserLauncher: ComponentChildren) => (
    <>
      <MessageEditingContext.Provider value={editingContext}>
        {(active || staging) && !transcriptPaused && (
          <TranscriptViewport
            key={live.invalidation}
            client={client}
            sessionId={sessionId}
            window={incoming?.window ?? null}
            target={incoming?.target ?? { kind: "tail" }}
            position={live.position}
            active={active}
            seekingLatest={live.seekingLatest}
            drafts={live.ready?.drafts}
            stagedDrafts={incoming?.drafts}
            {...pane}
            beforeNavigate={onTranscriptNavigate}
            responseStatusContext={statusContext}
            emptyState={renderEmptyState()}
            renderPrepass={renderPrepass()}
            bottomDock={questionTray}
            notice={
              active && (
                <>
                  {live.error && (
                    <div class="chat-status" role="alert">
                      {live.error}{" "}
                      {(!live.projection || live.projection.retryable) && (
                        <button type="button" onClick={() => sync.retry(sessionId)}>
                          Retry
                        </button>
                      )}
                    </div>
                  )}
                  {live.projection && live.ready?.window && (
                    <div class="chat-status" role="status">
                      Showing last known transcript.
                    </div>
                  )}
                </>
              )
            }
          >
            {renderPendingStatus()}
          </TranscriptViewport>
        )}
      </MessageEditingContext.Provider>
      {chat.messageEdit &&
        snapshot &&
        chat.messageEdit.target.historyRevision !== snapshot.historyRevision &&
        !chat.messageEdit.submission && (
          <InlineMessageEditor
            context={editingContext}
            draft={chat.messageEdit}
            onCancel={() => messageEditing.cancel(sessionId)}
          />
        )}
      {active && (
        <UserQuestions
          client={client}
          sessionId={sessionId}
          connected={ready}
          notice={questionCursor}
          browserOwners={browserOwners}
          panelRef={questionPanel}
          trayRef={questionTray}
          onQuestionAvailability={setHasQuestion}
          onOpenBrowser={(ownerId) =>
            setBrowserRequest((previous) => ({ ownerId, sequence: (previous?.sequence ?? 0) + 1 }))
          }
        />
      )}
      <Composer
        browserLauncher={browserLauncher}
        input={composerInput}
        subagentProviders={
          active && (
            <SubagentProviderControl
              sessionId={sessionId}
              sessionClient={client}
              providerClient={providerClient}
              ready={ready}
              saving={savingSubagentProviders}
              saveError={
                subagentProviderError?.sessionId === sessionId
                  ? subagentProviderError.message
                  : null
              }
              onSave={(ids) => commands.saveSubagentProviders(sessionId, ids)}
            />
          )
        }
        indicators={
          <SessionIndicators
            contextUsage={
              sameContextModel(contextSelection, indicatorSnapshot?.latestLlmSelection ?? null)
                ? (indicatorSnapshot?.contextUsage ?? null)
                : null
            }
            contextWindow={contextSelection?.contextWindow ?? null}
            compaction={{
              offerCompact,
              offerCancel,
              status: currentCompactionStatus,
              message: compaction && "message" in compaction ? compaction.message : null,
              unavailableReason: indicatorSnapshot?.compactionUnavailableReason ?? null,
              onCheck: compaction?.phase === "uncertain" && ready ? refreshSession : undefined,
              onCancel:
                snapshot && offerCancel
                  ? () => void commands.cancelCompaction(sessionId, snapshot)
                  : undefined,
              onCompact:
                snapshot && offerCompact
                  ? () => {
                      if (!workingDirectoryGate.current)
                        void commands.compact(sessionId, snapshot, true, defaultSelection);
                    }
                  : undefined,
            }}
            workingTime={indicatorSnapshot?.workingTime ?? null}
            agentTimeClient={client}
            active={active && visible && notice !== null}
            fenced={indicatorSnapshot?.admissionFenced ?? true}
            sessionId={sessionId}
            usageActive={active && visible}
            usageBusy={usageBusy}
            usageRefresh={usageRefresh}
            pushedUsage={facts?.metrics ?? null}
            promptCache={promptCache}
          />
        }
        text={chat.draft}
        submissionNotice={
          acknowledged && chat.pending?.status !== "uncertain"
            ? chat.pending
              ? "Sending…"
              : "Input accepted"
            : null
        }
        hasImages={hasComposerImages}
        imagePreviews={
          <DraftImagePreviews
            sessionId={sessionId}
            images={chat.draftImages}
            uploads={composerUploads}
            input={composerInput}
            onRemove={(imageId) => removeDraftImage(sessionId, imageId)}
            modelError={tooManyImages ? imageLimitError : imageBlocked ? imageModelError : null}
            paused={!active}
          />
        }
        onTextChange={(text) => {
          editDraft(sessionId, text);
        }}
        models={models.options}
        modelKey={modelKey}
        modelLabel={modelOption?.modelLabel ?? composerSelection?.modelId ?? "Select model"}
        onModelChange={(key) => {
          const option = models.options.find((model) => model.key === key);
          if (option) choose(selectModelOption(option, selection?.reasoningEffort));
        }}
        reasoningEffort={reasoningEffort}
        reasoningOptions={reasoningOptions}
        onReasoningChange={(effort) => {
          if (selection) choose({ ...selection, reasoningEffort: effort });
        }}
        selectionLocked={state.selectionLocked}
        configurationPending={executionSettingsSaving}
        canSend={
          state.canSend && !sendingBlocked && !workingDirectoryLocked && !executionSettingsSaving
        }
        canContinue={
          state.canContinue &&
          !hasComposerImages &&
          !workingDirectoryLocked &&
          !executionSettingsSaving
        }
        continuationAvailable={state.continuationAvailable}
        working={Boolean(indicatorSnapshot?.unsettledExecutionId) && !executionPaused}
        manualCompaction={manualCompaction}
        stopping={indicatorState.executionStatus === "stopping"}
        canStop={canStop}
        executionId={
          executionPaused
            ? null
            : (indicatorSnapshot?.unsettledExecutionId ?? chat.knownExecutionId)
        }
        activityEnabled={active}
        activityClient={ready ? client : null}
        activitySessionId={sessionId}
        starting={
          (!indicatorSnapshot?.unsettledExecutionId || executionPaused) &&
          (indicatorState.executionStatus === "accepted" ||
            chat.pending?.status === "sending" ||
            chat.pendingContinuation?.status === "sending")
        }
        backgroundWork={
          indicatorState.active &&
          indicatorSnapshot?.isWaitingForBackgroundTools === true &&
          !indicatorSnapshot.isCompacting &&
          !indicatorSnapshot.requiresRecovery
        }
        backgroundTools={ready ? (indicatorSnapshot?.backgroundTools ?? null) : null}
        onSend={() => {
          if (
            !workingDirectoryGate.current &&
            !sendingBlocked &&
            !composerUploads.pending() &&
            snapshot
          )
            void commands
              .send(
                sessionId,
                snapshot,
                state.active,
                state.canSend,
                defaultSelection,
                (submissionId) => {
                  setLocalSubmission(submissionId);
                  onTranscriptSend?.(sessionId);
                },
              )
              .then((receipt) => {
                if (receipt?.acceptance === "accepted") onSendAccepted?.(sessionId);
              });
        }}
        onContinue={() => {
          if (!workingDirectoryGate.current && !composerUploads.pending() && snapshot)
            void commands.continueSession(sessionId, snapshot, state.canContinue, defaultSelection);
        }}
        onStop={stopRun}
        hasProviders={models.hasProviders}
        loadingModels={models.loading}
        refreshingModels={models.refreshing}
        modelsError={models.error}
        onRetryModels={models.canRetry ? () => void models.retry() : undefined}
        onSetUpProvider={onSetUpProvider}
      />
    </>
  );

  return (
    <section
      ref={panel}
      id={active ? "chat-view" : undefined}
      hidden={!active && !staging}
      inert={staging}
      data-chat-session={sessionId}
      class={staging ? "chat-view transcript-chat-candidate" : "chat-view"}
      role="tabpanel"
      aria-labelledby={`tab-${sessionId}`}
    >
      <BrowserViewer
        sessionId={sessionId}
        active={active}
        refresh={refresh}
        browserRefresh={browserRefresh}
        openRequest={browserRequest}
        onReturnToQuestion={hasQuestion ? () => questionPanel.current?.focus() : undefined}
        onOwnersChange={setBrowserOwners}
      >
        {renderChat}
      </BrowserViewer>
    </section>
  );
}
